using System.Globalization;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Domains;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Sites;

/// <summary>
/// A site in the list: its name and address, what it serves (a version of its files, or an app), its last visit, and when
/// it goes on its own (its time to live; null for an app's name, or with no limit).
/// </summary>
public sealed record SiteSummary(int Id, string Name, string? Address, int? AppId, string? AppName, string? AppKey, SiteVersion? Current, int Versions,
    DateTime CreatedAt, DateTime UpdatedAt, DateTime? VisitedAt = null, SiteExpiry? Expires = null, string? Domain = null)
{
    public bool IsApp => AppId is not null;
}

/// <summary>The orders the Sites list can be in: by when each changed, its name, what it serves (its size), or when it expires.</summary>
public enum SiteSort { Changed, Name, Serves, Expires }

/// <summary>A site asked to be replaced isn't there (deleted, or gone at the end of its time to live).</summary>
public sealed class SiteGoneException(string message) : InvalidOperationException(message);

/// <summary>A page of the list, and how many sites match in all.</summary>
public sealed record SiteListPage(IReadOnlyList<SiteSummary> Sites, int Total, int Page, int PageSize);

/// <summary>A site with every version of its files Gitberth keeps, newest first.</summary>
public sealed record SiteDetail(SiteSummary Summary, IReadOnlyList<SiteVersion> Versions);

/// <summary>What an upload did: the site, and its new version (files) or the app it made, and a sentence that says so.</summary>
/// <param name="Unchanged">The upload held what the site serves already: nothing changed.</param>
public sealed record SitePut(SiteSummary Site, bool Created, bool Unchanged, int? DeploymentId, string Message);

/// <summary>
/// The sites: names under the sites domain (my-site.example.net), each answered by Gitberth's edge, so a new one needs
/// nothing in Cloudflare and there can be thousands. A site of files serves a version of an uploaded folder as it is
/// (kept as /data/sites/&lt;id&gt;/&lt;sha&gt;.tar, the newest <see cref="Kept"/> of them, unpacked into the edge's own volume);
/// an app's site name sends its visitors to the app's web port. An upload that's a project (a package.json, a
/// Dockerfile…) becomes an app, with the name. A site of files goes at the end of its time to live (<see cref="SiteLifetime"/>:
/// 24 hours, or 6 without a visit, unless the Sites page says otherwise).
/// </summary>
public sealed class SiteService(IDbContextFactory<GitberthDb> dbFactory, SettingsService settings, DomainService domains, ISitesEdge files,
    UploadStore uploads, UploadApps uploadApps, ProjectAnalyzer analyzer, GitberthOptions options, ILogger<SiteService> logger, Audit.AuditLog? audit = null)
{
    /// <summary>How many versions of a site's files are kept (Roll back's choices); the one it serves always among them.</summary>
    public const int Kept = 5;

    /// <summary>How many sites a page of the list shows.</summary>
    public const int PageSize = 50;

    // One change to the sites at a time (a version in place, a name changed, a site gone); packing an upload comes before.
    private readonly SemaphoreSlim _gate = new(1, 1);
    // One pass of the keeper at a time; another asked for meanwhile runs once after it.
    private readonly SemaphoreSlim _keeping = new(1, 1);
    private int _keepAgain;

    /// <summary>
    /// Said after the sites change, however they were changed (a page, the API, the keeper): a site put up, a new version,
    /// a roll back, a rename, a delete or an expiry, an app's site name, visits noted, or the sites' settings. The pages that
    /// show sites load them again.
    /// </summary>
    public event Action? Changed;

    private void Tell()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogDebug(ex, "A page didn't take the news of the sites' change");
        }
    }

    /// <summary>/data/sites: every site's kept versions, by its ID.</summary>
    public string Root => Path.Combine(options.DataDir, "sites");

    private string DirOf(int siteId) => Path.Combine(Root, siteId.ToString(CultureInfo.InvariantCulture));

    private string TarOf(int siteId, string sha) => Path.Combine(DirOf(siteId), sha + ".tar");

    // Why the person acting now may not do an act, in their words; null when they may (or nobody acts: Gitberth's own jobs).
    // Changing a site is changing apps (ChangeApps); the sites' domains, names and time to live are Gitberth's own settings,
    // as Settings › Sites keeps them (the security review of 2026-12-21).
    private static string? Refused(Security.Act act) => Security.Rights.Permits(act) ? null : Security.Rights.Refusal(Security.Rights.Acting, act);

    // ---- The domains ----

    /// <summary>The domains the sites live under, the default for new sites first; none when sites are off.</summary>
    public Task<IReadOnlyList<string>> DomainsAsync(CancellationToken ct = default) => domains.SitesDomainsAsync(ct);

    /// <summary>The default domain the sites live under (example.net), where new ones go; null when sites are off.</summary>
    public Task<string?> DomainAsync(CancellationToken ct = default) => domains.SitesDomainAsync(ct);

    // Both settings: the list, and the default alone (what a Gitberth before 1.17 reads).
    private async Task SaveDomainsAsync(IReadOnlyList<string> list, CancellationToken ct)
    {
        await settings.SetAsync(SettingKeys.SitesDomains, SiteDomains.Serialize(list), ct);
        await settings.SetAsync(SettingKeys.SitesDomain, list.Count > 0 ? list[0] : null, ct);
    }

    /// <summary>
    /// Another domain the sites may live under (example.org), or their first: checked first (domains on, the token sees its
    /// zone, *.domain nobody else's), then its catch-all route and DNS record are made. The first is the default, where new
    /// sites go. Returns why it can't, or null.
    /// </summary>
    public async Task<(string? Error, SyncReport? Report)> AddDomainAsync(string? input, CancellationToken ct = default)
    {
        if (Refused(Security.Act.Settings) is { } refused) return (refused, null);
        var domain = DomainNames.Normalize(input);
        if (DomainNames.Problem(domain) is { } problem) return (problem.Replace("app.example.com", "example.net"), null);
        var before = await DomainsAsync(ct);
        if (before.Contains(domain!)) return ($"The sites live under {domain} already.", null);
        if (await domains.SitesDomainProblemAsync(domain!, ct) is { } why) return (why, null);
        // A second domain: every site's folder in the edge is marked with its domain first, as the edge then looks for that.
        if (before.Count == 1) await KeepAsync(ct);
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            if (await db.DomainRemovals.FindAsync(["*." + domain], ct) is { } returning) db.DomainRemovals.Remove(returning);
            await db.SaveChangesAsync(ct);
        }
        var after = before.Append(domain!).ToList();
        await SaveDomainsAsync(after, ct);
        audit?.Record(new Audit.AuditEntry("sites.domain", before.Count == 0 ? $"Put the sites under {domain}." : $"Added {domain} to the sites' domains.")
        {
            Target = domain, Changes = [new("Sites' domains", SiteDomains.Words(before), SiteDomains.Words(after))],
        });
        Tell();
        var report = await domains.SyncAsync(ct);
        RequestKeep();
        return (null, report);
    }

    /// <summary>How many sites (of files and apps') are under a domain now.</summary>
    public async Task<int> CountUnderAsync(string domain, CancellationToken ct = default) =>
        (await CountsByDomainAsync(ct)).GetValueOrDefault(domain);

    /// <summary>How many sites (of files and apps') are under each of the sites' domains now.</summary>
    public async Task<IReadOnlyDictionary<string, int>> CountsByDomainAsync(CancellationToken ct = default)
    {
        var list = await DomainsAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var all = await db.Sites.AsNoTracking().Select(s => s.Domain).ToListAsync(ct);
        return list.ToDictionary(d => d, d => all.Count(x => SiteDomains.Of(x, list) == d), StringComparer.Ordinal);
    }

    /// <summary>
    /// Takes a domain off the sites: its catch-all route and the DNS record Gitberth added go, and its sites go under the
    /// default domain, keeping their names (when it was the default, the next one becomes the default). With no other
    /// domain, no site answers until there's one again; the sites and their versions stay. Returns why it can't, or null.
    /// </summary>
    public async Task<string?> RemoveDomainAsync(string domain, CancellationToken ct = default)
    {
        if (Refused(Security.Act.Settings) is { } refused) return refused;
        var before = await DomainsAsync(ct);
        if (!before.Contains(domain)) return $"The sites don't live under {domain}.";
        var after = before.Where(d => d != domain).ToList();
        var to = after.Count > 0 ? after[0] : null;
        int moved;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var old = "*." + domain;
            if (await db.DomainRemovals.FindAsync([old], ct) is null) db.DomainRemovals.Add(new DomainRemoval { Hostname = old });
            await db.SaveChangesAsync(ct);
            // Its sites go under the default; with no domain left they have none, and go under whichever comes next.
            var known = before.ToList();
            moved = before[0] == domain
                ? await db.Sites.Where(s => s.Domain == null || s.Domain == domain || !known.Contains(s.Domain)).ExecuteUpdateAsync(u => u.SetProperty(s => s.Domain, to), ct).InPlainWords()
                : await db.Sites.Where(s => s.Domain == domain).ExecuteUpdateAsync(u => u.SetProperty(s => s.Domain, to), ct).InPlainWords();
            await SaveDomainsAsync(after, ct);
        }
        finally
        {
            _gate.Release();
        }
        audit?.Record(new Audit.AuditEntry("sites.domain", to is null ? $"Took the sites off {domain}: no site answers until they have a domain again."
            : moved == 0 ? $"Took {domain} off the sites' domains." : $"Took {domain} off the sites' domains: {Plural(moved, "site")} went under {to}.")
        {
            Target = domain, Changes = [new("Sites' domains", SiteDomains.Words(before), SiteDomains.Words(after))],
        });
        Tell();
        await domains.SyncAsync(ct);
        RequestKeep();
        return null;
    }

    /// <summary>A domain the sites live under becomes the default: new sites go under it. The sites there stay where they are. Returns why it can't, or null.</summary>
    public async Task<string?> SetDefaultDomainAsync(string domain, CancellationToken ct = default)
    {
        if (Refused(Security.Act.Settings) is { } refused) return refused;
        var before = await DomainsAsync(ct);
        if (!before.Contains(domain)) return $"The sites don't live under {domain}.";
        if (before[0] == domain) return null;
        var after = before.Where(d => d != domain).Prepend(domain).ToList();
        await _gate.WaitAsync(ct);
        try
        {
            // The sites that are under the old default without saying so keep it.
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var known = before.ToList();
            await db.Sites.Where(s => s.Domain == null || !known.Contains(s.Domain)).ExecuteUpdateAsync(u => u.SetProperty(s => s.Domain, before[0]), ct).InPlainWords();
            await SaveDomainsAsync(after, ct);
        }
        finally
        {
            _gate.Release();
        }
        audit?.Record(new Audit.AuditEntry("sites.domain", $"New sites go under {domain} now.")
        {
            Target = domain, Changes = [new("Default domain", before[0], domain)],
        });
        Tell();
        return null;
    }

    /// <summary>
    /// A site (of files, or an app's) moves under another of the sites' domains, keeping its name: its old address stops
    /// answering at once. Returns why it can't, or null.
    /// </summary>
    public async Task<string?> MoveAsync(string name, string domain, CancellationToken ct = default)
    {
        if (Refused(Security.Act.ChangeApps) is { } refused) return refused;
        var list = await DomainsAsync(ct);
        if (!list.Contains(domain)) return $"The sites don't live under {domain}: add it in Settings › Sites first.";
        bool app;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var site = await db.Sites.FirstOrDefaultAsync(s => s.Name == name, ct);
            if (site is null) return $"There's no site called {name}.";
            var before = SiteDomains.Of(site.Domain, list);
            if (before == domain) return null;
            if (await HostProblemAsync(db, $"{name}.{domain}", ct) is { } problem) return problem;
            site.Domain = domain;
            site.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            Tell();
            app = site.AppId is not null;
            if (!app && await EdgeAsync(ct) is null && await files.MarkAsync(new Dictionary<string, string> { [name] = domain }, ct) is { } why)
                logger.LogWarning("Couldn't mark {Site} as under {Domain} in Gitberth's edge: {Why}", name, domain, why);
            audit?.Record(new Audit.AuditEntry("site.move", $"Moved the site {name} from {before} to {domain}: {SiteNames.Address(name, domain)}.")
            {
                AppId = site.AppId, Target = name, Changes = [new("Domain", before, domain)],
            });
        }
        finally
        {
            _gate.Release();
        }
        if (app) await domains.SyncAsync(ct);
        return null;
    }

    private static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n:N0} {word}s";

    // ---- The list ----

    /// <summary>Which way a column sorts first: the newest change and the biggest site first; names and the soonest to expire from the top.</summary>
    public static bool StartsDescending(SiteSort sort) => sort is SiteSort.Changed or SiteSort.Serves;

    /// <summary>
    /// A page of the sites, newest change first unless <paramref name="sort"/> says otherwise; with <paramref name="search"/>,
    /// only names that contain it.
    /// </summary>
    public async Task<SiteListPage> ListAsync(string? search, int page = 1, int pageSize = PageSize, SiteSort sort = SiteSort.Changed, bool descending = true,
        CancellationToken ct = default)
    {
        var domain = await DomainsAsync(ct);
        var limits = await LifetimeAsync(ct);
        pageSize = Math.Clamp(pageSize, 1, 500);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.Sites.AsNoTracking();
        var term = (search ?? "").Trim().ToLowerInvariant();
        if (term.Length > 0) query = query.Where(s => s.Name.Contains(term));
        var total = await query.CountAsync(ct);
        var pages = Math.Max(1, (total + pageSize - 1) / pageSize);
        page = Math.Clamp(page, 1, pages);
        List<SiteDefinition> rows;
        if (sort is SiteSort.Name or SiteSort.Changed)
        {
            var ordered = sort == SiteSort.Name
                ? descending ? query.OrderByDescending(s => s.Name) : query.OrderBy(s => s.Name)
                : descending ? query.OrderByDescending(s => s.UpdatedAt).ThenBy(s => s.Name) : query.OrderBy(s => s.UpdatedAt).ThenBy(s => s.Name);
            rows = await ordered.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        }
        else
        {
            // What a site serves and when it expires aren't columns: every match is read, put in order here, and a page taken.
            var all = await query.ToListAsync(ct);
            IEnumerable<SiteDefinition> ordered;
            if (sort == SiteSort.Serves)
            {
                var ids = all.Where(r => r.CurrentVersionId is not null).Select(r => r.CurrentVersionId!.Value).ToList();
                var sizes = await db.SiteVersions.AsNoTracking().Where(v => ids.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.Size, ct);
                long Size(SiteDefinition r) => r.CurrentVersionId is int c && sizes.TryGetValue(c, out var bytes) ? bytes : 0;
                // Sites of files by their size; apps' names, which serve an app, after them.
                ordered = descending
                    ? all.OrderByDescending(r => r.AppId is not null).ThenByDescending(Size).ThenBy(r => r.Name, StringComparer.Ordinal)
                    : all.OrderBy(r => r.AppId is not null).ThenBy(Size).ThenBy(r => r.Name, StringComparer.Ordinal);
            }
            else
            {
                // The soonest first; what never expires (an app's name, or no limit) after the rest.
                DateTime At(SiteDefinition r) => r.AppId is null && limits.Of(r.CreatedAt, r.UpdatedAt, r.VisitedAt) is { } expiry ? expiry.At : DateTime.MaxValue;
                ordered = descending
                    ? all.OrderByDescending(At).ThenBy(r => r.Name, StringComparer.Ordinal)
                    : all.OrderBy(At).ThenBy(r => r.Name, StringComparer.Ordinal);
            }
            rows = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        }
        return new SiteListPage(await SummariesAsync(db, rows, domain, limits, ct), total, page, pageSize);
    }

    // ---- A version's files, for the explorer ----

    /// <summary>
    /// What a folder of a site holds: of the version it serves, or another it keeps (<paramref name="versionId"/>), read
    /// from the tar Gitberth keeps. A folder that isn't there is the root. Null when there's no such site of files or
    /// version, or its files aren't kept here.
    /// </summary>
    public async Task<SiteFolder?> BrowseAsync(string name, int? versionId, string? path, CancellationToken ct = default)
    {
        if (await VersionOfAsync(name, versionId, ct) is not { } found) return null;
        var files = await SiteBrowser.IndexAsync(found.Tar, ct);
        var at = SiteBrowser.Clean(path);
        if (!SiteBrowser.HasFolder(files, at)) at = "";
        var (entries, cut) = SiteBrowser.Folder(files, at);
        return new SiteFolder(found.Version, at, entries, cut);
    }

    /// <summary>A file of a site's version, for a look at it; null when it isn't there.</summary>
    public async Task<SiteFile?> ReadFileAsync(string name, int? versionId, string path, CancellationToken ct = default) =>
        await VersionOfAsync(name, versionId, ct) is { } found ? await SiteBrowser.ReadAsync(found.Tar, SiteBrowser.Clean(path), ct) : null;

    private async Task<(SiteVersion Version, string Tar)?> VersionOfAsync(string name, int? versionId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Name == name && s.AppId == null, ct);
        if (site is null || (versionId ?? site.CurrentVersionId) is not int id) return null;
        var version = await db.SiteVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id && v.SiteId == site.Id, ct);
        if (version is null) return null;
        var tar = TarOf(site.Id, version.Sha);
        return File.Exists(tar) ? (version, tar) : null;
    }

    /// <summary>How many sites there are, of files and of apps.</summary>
    public async Task<(int Files, int Apps)> CountAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var apps = await db.Sites.CountAsync(s => s.AppId != null, ct);
        return (await db.Sites.CountAsync(ct) - apps, apps);
    }

    /// <summary>A site by its name, with its versions; null when there's none.</summary>
    public async Task<SiteDetail?> GetAsync(string name, CancellationToken ct = default)
    {
        var domain = await DomainsAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Name == name, ct);
        if (row is null) return null;
        var versions = await db.SiteVersions.AsNoTracking().Where(v => v.SiteId == row.Id).OrderByDescending(v => v.Id).ToListAsync(ct);
        return new SiteDetail((await SummariesAsync(db, [row], domain, await LifetimeAsync(ct), ct))[0], versions);
    }

    /// <summary>The site name an app has, or null.</summary>
    public async Task<SiteSummary?> ForAppAsync(int appId, CancellationToken ct = default)
    {
        var domain = await DomainsAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.AppId == appId, ct);
        return row is null ? null : (await SummariesAsync(db, [row], domain, SiteLifetime.Default, ct))[0];
    }

    private static async Task<List<SiteSummary>> SummariesAsync(GitberthDb db, List<SiteDefinition> rows, IReadOnlyList<string> domains, SiteLifetime limits, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var currentIds = rows.Where(r => r.CurrentVersionId is not null).Select(r => r.CurrentVersionId!.Value).ToList();
        var current = await db.SiteVersions.AsNoTracking().Where(v => currentIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct);
        var counts = await db.SiteVersions.AsNoTracking().Where(v => ids.Contains(v.SiteId)).GroupBy(v => v.SiteId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var appIds = rows.Where(r => r.AppId is not null).Select(r => r.AppId!.Value).ToList();
        var apps = await db.Apps.AsNoTracking().Where(a => appIds.Contains(a.Id)).Select(a => new { a.Id, a.Name, Key = a.Container ?? "gb-" + a.Slug })
            .ToDictionaryAsync(a => a.Id, ct);
        return rows.Select(r => (Row: r, Under: SiteDomains.Of(r.Domain, domains))).Select(x => (r: x.Row, x.Under)).Select(x => new SiteSummary(x.r.Id, x.r.Name, x.Under is null ? null : SiteNames.Address(x.r.Name, x.Under), x.r.AppId,
            x.r.AppId is int a && apps.TryGetValue(a, out var app) ? app.Name : null, x.r.AppId is int k && apps.TryGetValue(k, out var keyed) ? keyed.Key : null,
            x.r.CurrentVersionId is int c && current.TryGetValue(c, out var v) ? v : null, counts.GetValueOrDefault(x.r.Id), x.r.CreatedAt, x.r.UpdatedAt,
            x.r.VisitedAt, x.r.AppId is null ? limits.Of(x.r.CreatedAt, x.r.UpdatedAt, x.r.VisitedAt) : null, x.Under)).ToList();
    }

    // ---- Names ----

    /// <summary>
    /// Why a site can't have this name, or null when it can: a DNS label, not another site's (or app's) under any domain,
    /// and, under <paramref name="domain"/> (the default when null), not an app's own domain, nor where the webhooks or the
    /// status page are reached.
    /// </summary>
    public async Task<string?> NameProblemAsync(string name, int? exceptSiteId = null, string? domain = null, CancellationToken ct = default)
    {
        if (SiteNames.Problem(name) is { } problem) return problem;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Name == name && s.Id != exceptSiteId, ct) is { } other)
            return other.AppId is null ? $"There's a site called {name} already." : $"{name} is an app's site name already.";
        if ((domain ?? await DomainAsync(ct)) is { } under && await HostProblemAsync(db, $"{name}.{under}", ct) is { } taken) return taken;
        return null;
    }

    // Why a site's address can't be this host: an app's own domain, or where the webhooks or the status page are reached.
    private static async Task<string?> HostProblemAsync(GitberthDb db, string host, CancellationToken ct)
    {
        if (await db.Domains.AsNoTracking().AnyAsync(d => d.Hostname == host, ct)) return $"{host} is an app's own domain, so a site can't have it.";
        if (await db.Settings.AsNoTracking().AnyAsync(s => (s.Key == SettingKeys.GitHubWebhookHost || s.Key == SettingKeys.StatusHost) && s.Value == host, ct))
            return $"{host} is where Gitberth's webhooks or its status page are reached, so a site can't have it.";
        return null;
    }

    /// <summary>A name that's free (under <paramref name="domain"/>, the default when null): the one asked for, or with a short random tag after it.</summary>
    public async Task<string> FreeNameAsync(string wanted, string? domain = null, CancellationToken ct = default)
    {
        if (await NameProblemAsync(wanted, domain: domain, ct: ct) is null) return wanted;
        for (var i = 0; i < 20; i++)
        {
            var tagged = SiteNames.Tagged(wanted);
            if (await NameProblemAsync(tagged, domain: domain, ct: ct) is null) return tagged;
        }
        throw new InvalidOperationException($"Gitberth couldn't find a free name like {wanted}. Choose one.");
    }

    /// <summary>The value of <see cref="SettingKeys.SitesNames"/> that gives new sites random names.</summary>
    public const string RandomNames = "random";

    /// <summary>Whether a new site nobody named gets a random name (3fa9) rather than one after what was uploaded.</summary>
    public async Task<bool> RandomNamesAsync(CancellationToken ct = default) => await settings.GetAsync(SettingKeys.SitesNames, ct) == RandomNames;

    /// <summary>New sites nobody names get random names, or names after what was uploaded. The sites there are keep theirs.</summary>
    public async Task SetRandomNamesAsync(bool random, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Settings);
        var before = await RandomNamesAsync(ct);
        if (before == random) return;
        await settings.SetAsync(SettingKeys.SitesNames, random ? RandomNames : null, ct);
        static string Said(bool r) => r ? "Random" : "After the folder";
        audit?.Record(new Audit.AuditEntry("sites.names", random
            ? $"New sites get random names of {SiteNames.RandomDigits} hex digits, like {SiteNames.RandomExample}."
            : "New sites are named after the folder or file uploaded.")
        {
            Changes = [new("New sites' names", Said(before), Said(random))],
        });
        Tell();
    }

    /// <summary>
    /// The name of a new site nobody named: a free random one of 4 hex digits when the Sites page says so, otherwise the
    /// one after what was uploaded (with a short tag when that's taken).
    /// </summary>
    public async Task<string> NewNameAsync(string? uploaded, string? domain = null, CancellationToken ct = default) =>
        await RandomNamesAsync(ct) ? await FreeRandomNameAsync(domain, ct) : await FreeNameAsync(SiteNames.Suggest(uploaded), domain, ct);

    /// <summary>A free random name of 4 hex digits (3fa9): no site's, and none a site can't have (an app's own domain, say).</summary>
    /// <exception cref="InvalidOperationException">Every one of them is taken.</exception>
    public async Task<string> FreeRandomNameAsync(string? domain = null, CancellationToken ct = default)
    {
        HashSet<string> taken;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            taken = (await db.Sites.AsNoTracking().Where(s => s.Name.Length == SiteNames.RandomDigits).Select(s => s.Name).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        while (SiteNames.RandomName(taken) is { } name)
        {
            if (await NameProblemAsync(name, domain: domain, ct: ct) is null) return name;
            taken.Add(name);
        }
        throw new InvalidOperationException($"Every random name of {SiteNames.RandomDigits} hex digits is taken. Give the site a name, or have new sites named after their folders on the Sites page.");
    }

    // ---- Time to live ----

    /// <summary>The sites' time to live, as the Sites page sets it: 24 hours at most and 6 without a visit unless set otherwise.</summary>
    public async Task<SiteLifetime> LifetimeAsync(CancellationToken ct = default) =>
        new(HoursOf(await settings.GetAsync(SettingKeys.SitesLifetime, ct), SiteLifetime.Default.MaxHours),
            HoursOf(await settings.GetAsync(SettingKeys.SitesIdle, ct), SiteLifetime.Default.IdleHours));

    private static int HoursOf(string? value, int unset) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var hours) && SiteLifetime.Problem(hours) is null ? hours : unset;

    /// <summary>
    /// The sites' time to live: hours at most, and hours without a visit (0: no limit). A site past it goes within a minute.
    /// Returns why it can't be set, or null.
    /// </summary>
    public async Task<string?> SetLifetimeAsync(int maxHours, int idleHours, CancellationToken ct = default)
    {
        if (Refused(Security.Act.Settings) is { } refused) return refused;
        if ((SiteLifetime.Problem(maxHours) ?? SiteLifetime.Problem(idleHours)) is { } problem) return problem;
        var before = await LifetimeAsync(ct);
        var after = new SiteLifetime(maxHours, idleHours);
        if (before == after) return null;
        static string? Stored(int hours, int unset) => hours == unset ? null : hours.ToString(CultureInfo.InvariantCulture);
        await settings.SetAsync(SettingKeys.SitesLifetime, Stored(maxHours, SiteLifetime.Default.MaxHours), ct);
        await settings.SetAsync(SettingKeys.SitesIdle, Stored(idleHours, SiteLifetime.Default.IdleHours), ct);
        audit?.Record(new Audit.AuditEntry("sites.lifetime", $"Set the sites' time to live: {after.Sentence}")
        {
            Changes = [new("Time to live", before.Short, after.Short)],
        });
        Tell();
        return null;
    }

    /// <summary>How many sites of files are past a time to live (by the visits noted so far): what saving it would delete.</summary>
    public async Task<int> DueCountAsync(SiteLifetime limits, DateTime? now = null, CancellationToken ct = default)
    {
        if (!limits.Limited) return 0;
        var at = now ?? DateTime.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Sites.AsNoTracking().Where(s => s.AppId == null).Select(s => new { s.CreatedAt, s.UpdatedAt, s.VisitedAt }).ToListAsync(ct);
        return rows.Count(r => limits.Due(r.CreatedAt, r.UpdatedAt, r.VisitedAt, at, visitsKnown: true) is not null);
    }

    // One pass of ExpireAsync at a time (the keeper's, Check again's).
    private readonly SemaphoreSlim _expiring = new(1, 1);

    /// <summary>
    /// The edge's visits noted (each site's <see cref="SiteDefinition.VisitedAt"/>), then every site of files past its time to
    /// live deleted, as Delete does, with an audit entry by Gitberth that says why. Without the edge's visits (no domain,
    /// or the edge not running with the sites) a recent visit may be missing, so only a site's age counts then. The keeper
    /// runs it every minute; Check again too. Returns how many sites went.
    /// </summary>
    public async Task<int> ExpireAsync(DateTime? now = null, CancellationToken ct = default)
    {
        if (!await _expiring.WaitAsync(0, ct)) return 0;
        try
        {
            List<SiteDefinition> rows;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
                rows = await db.Sites.AsNoTracking().Where(s => s.AppId == null).ToListAsync(ct);
            if (rows.Count == 0) return 0;
            var visits = await DomainAsync(ct) is not null && await EdgeAsync(ct) is null ? await files.VisitsAsync(ct) : null;
            if (visits is { Count: > 0 }) await NoteVisitsAsync(rows, visits, ct);
            var limits = await LifetimeAsync(ct);
            if (!limits.Limited) return 0;
            var at = now ?? DateTime.UtcNow;
            var known = visits is not null;
            var gone = 0;
            foreach (var row in rows.Where(r => limits.Due(r.CreatedAt, r.UpdatedAt, r.VisitedAt, at, known) is not null).ToList())
            {
                // Asked again of the row as it is now: a new version meanwhile keeps the site, and so does a new one with the name.
                var (removed, _) = await DeleteSiteAsync(row.Name, s => s.Id == row.Id ? limits.Due(s.CreatedAt, s.UpdatedAt, s.VisitedAt, at, known) : null, ct);
                if (removed) gone++;
            }
            if (gone > 0) logger.LogInformation("{Count} site(s) went at the end of their time to live", gone);
            return gone;
        }
        finally
        {
            _expiring.Release();
        }
    }

    // The edge's visits into the sites' rows where they're newer (the rows given too); a site renamed meanwhile isn't touched.
    private async Task NoteVisitsAsync(List<SiteDefinition> rows, Dictionary<string, DateTime> visits, CancellationToken ct)
    {
        var newer = rows.Where(r => visits.TryGetValue(r.Name, out var seen) && (r.VisitedAt is null || seen > r.VisitedAt)).ToList();
        if (newer.Count == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var row in newer)
        {
            var seen = visits[row.Name];
            await db.Sites.Where(s => s.Id == row.Id && s.Name == row.Name && (s.VisitedAt == null || s.VisitedAt < seen))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.VisitedAt, seen), ct).InPlainWords();
            row.VisitedAt = seen;
        }
        await tx.CommitAsync(ct);
        Tell();
    }

    // ---- Uploads ----

    /// <summary>
    /// An upload as a site: a new site (<paramref name="name"/> null: named from the upload, with a tag when that's taken; or
    /// the name given), or a new version of the site called <paramref name="name"/>. Files are packed, kept and put in place
    /// at once; a project becomes an app with the name (only when <paramref name="mayMakeApp"/>, and never as a new version of
    /// a site of files). The staged upload is used up either way.
    /// </summary>
    /// <exception cref="UploadRefusedException">What's wrong with it, in a sentence.</exception>
    /// <exception cref="InvalidOperationException">A name that can't be used, or a site that can't take it.</exception>
    /// <param name="replace">Only a new version of the site called <paramref name="name"/>: when it isn't there, <see cref="SiteGoneException"/>.</param>
    public async Task<SitePut> PutAsync(StagedUpload staged, string? name, bool mayMakeApp, string? domain = null, bool replace = false, CancellationToken ct = default)
    {
        try
        {
            var list = await DomainsAsync(ct);
            if (list.Count == 0) throw new InvalidOperationException("Sites have no domain yet: choose one in Settings › Sites first.");
            string? chosen = null;
            if (!string.IsNullOrWhiteSpace(domain) && ((chosen = DomainNames.Normalize(domain)) is null || !list.Contains(chosen)))
                throw new InvalidOperationException($"The sites don't live under {domain.Trim()}: it's one of {string.Join(", ", list)}.");
            SiteDefinition? existing = null;
            if (name is not null)
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                existing = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Name == name, ct);
                if (existing is { AppId: not null }) throw new InvalidOperationException($"{name} is an app's site name: upload a new version on the app's page.");
                if (existing is not null && chosen is not null && SiteDomains.Of(existing.Domain, list) is var its && its != chosen)
                    throw new InvalidOperationException($"{name} is under {its}: move it to {chosen} on its page first, then put up its new version.");
                if (existing is null && replace)
                    throw new SiteGoneException($"There's no site called {name} to replace: it may have been deleted, or gone at the end of its time to live. Leave out ?replace= to put up a new one.");
                if (existing is null && await NameProblemAsync(name, domain: chosen ?? list[0], ct: ct) is { } problem) throw new InvalidOperationException(problem);
            }
            domain = existing is not null ? SiteDomains.Of(existing.Domain, list)! : chosen ?? list[0];
            var content = SiteFiles.Find(uploads.SourceOf(staged), analyzer);
            if (content.Project)
            {
                if (existing is not null)
                    throw new UploadRefusedException($"This upload is a project ({content.Kind}), not a site's files, so it can't be a new version of {existing.Name}. Upload the folder its files are built into (dist, build…).");
                if (!mayMakeApp) throw new UploadRefusedException($"This upload is a project ({content.Kind}) that Gitberth builds and runs as an app, which takes Admin access.");
                return await MakeAppAsync(staged, name, domain, ct);
            }
            if (content.Problem is { } unread) throw new UploadRefusedException(unread);
            Directory.CreateDirectory(Root);
            var packing = Path.Combine(Root, $".packing-{staged.Id}.tar");
            try
            {
                var packed = await SiteFiles.PackAsync(content.Root!, packing, ct, content.Listed);
                if (packed.Files == 0) throw new UploadRefusedException("There are no files in it to serve.");
                var put = await PlaceAsync(existing, name ?? await NewNameAsync(staged.Name, domain, ct), staged.Name, packing, packed, domain, content.Listed, ct);
                if (!put.Unchanged) Tell();
                return put;
            }
            finally
            {
                TryDeleteFile(packing);
            }
        }
        finally
        {
            uploads.Discard(staged.Id);
        }
    }

    // A project in the upload: made into an app as the API's upload makes one, and given the name. With random names, the
    // app is named after the upload (todo-api) and its site name is the random one.
    private async Task<SitePut> MakeAppAsync(StagedUpload staged, string? name, string domain, CancellationToken ct)
    {
        var siteName = name ?? await NewNameAsync(staged.Name, domain, ct);
        var appName = name is null && await RandomNamesAsync(ct) ? SiteNames.Suggest(staged.Name) : siteName;
        var made = await uploadApps.CreateDetectedAsync(staged, appName, ct);
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.Sites.Add(new SiteDefinition { Name = siteName, AppId = made.AppId, Domain = domain });
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
        Tell();
        audit?.Record(new Audit.AuditEntry("site.app", $"Gave the app {appName} the site name {siteName}: {SiteNames.Address(siteName, domain)}.")
        {
            AppId = made.AppId, AppName = appName, Target = siteName,
        });
        await domains.SyncAsync(ct);
        var site = await ForAppAsync(made.AppId, ct) ?? throw new InvalidOperationException("The site went missing.");
        return new SitePut(site, Created: true, Unchanged: false, made.DeploymentId,
            $"{made.Message} It's at {SiteNames.Address(siteName, domain)} once it runs.");
    }

    // The packed files as the site's newest version: kept, put in place in the edge, and the oldest beyond Kept removed.
    private async Task<SitePut> PlaceAsync(SiteDefinition? existing, string name, string fileName, string packing, SiteFiles.Packed packed, string domain, bool listed,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var found = existing is null ? null
                : await db.Sites.FirstOrDefaultAsync(s => s.Id == existing.Id, ct) ?? throw new InvalidOperationException($"{name} was removed meanwhile.");
            var created = found is null;
            SiteDefinition site;
            if (found is null)
            {
                if (await NameProblemAsync(name, domain: domain, ct: ct) is { } problem) throw new InvalidOperationException(problem);
                site = new SiteDefinition { Name = name, Domain = domain };
                db.Sites.Add(site);
                await db.SaveChangesAsync(ct);
            }
            else if ((site = found).CurrentVersionId is int currentId && await db.SiteVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == currentId, ct) is { } current
                && current.Sha == packed.Sha && File.Exists(TarOf(site.Id, current.Sha)))
            {
                var same = (await SummariesAsync(db, [site], await DomainsAsync(ct), await LifetimeAsync(ct), ct))[0];
                return new SitePut(same, Created: false, Unchanged: true, null, $"{fileName} holds what {name} serves already: nothing changed.");
            }
            Directory.CreateDirectory(DirOf(site.Id));
            var tar = TarOf(site.Id, packed.Sha);
            if (!File.Exists(tar)) File.Move(packing, tar);
            var version = new SiteVersion
            {
                SiteId = site.Id, Sha = packed.Sha, FileName = fileName, Size = packed.Bytes, Files = packed.Files, By = UploadApps.Who(),
            };
            db.SiteVersions.Add(version);
            await db.SaveChangesAsync(ct);
            var before = site.CurrentVersionId;
            site.CurrentVersionId = version.Id;
            site.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await PruneAsync(db, site, ct);
            var placed = await PutFilesAsync(site.Name, packed.Sha, tar, domain, ct);
            if (placed is not null) logger.LogWarning("The files of {Site} aren't in Gitberth's edge yet: {Why}", site.Name, placed);
            audit?.Record(new Audit.AuditEntry(created ? "site.create" : "site.version",
                created ? $"Put up the site {site.Name} from {fileName} ({UploadArchives.Size(packed.Bytes)}, {packed.Files} files): {SiteNames.Address(site.Name, domain)}."
                    : $"Put up a new version of the site {site.Name} from {fileName} ({UploadArchives.Size(packed.Bytes)}, {packed.Files} files).")
            {
                Target = site.Name,
                Changes = [new("Version", before?.ToString(CultureInfo.InvariantCulture), UploadArchives.Short(packed.Sha)), new("File", null, fileName)],
            });
            var summary = (await SummariesAsync(db, [site], await DomainsAsync(ct), await LifetimeAsync(ct), ct))[0];
            var where = SiteNames.Address(site.Name, domain);
            var message = created ? $"{site.Name} is up at {where}." : $"{site.Name} serves the new version at {where}.";
            if (listed) message += " It has no index.html, so it lists its files.";
            if (placed is not null) message += " Gitberth's edge doesn't have it yet: " + placed;
            return new SitePut(summary, created, Unchanged: false, null, message);
        }
        finally
        {
            _gate.Release();
        }
    }

    // The site's versions beyond the newest Kept go (never the one it serves), and their tars with them unless another kept
    // version has the same files.
    private async Task PruneAsync(GitberthDb db, SiteDefinition site, CancellationToken ct)
    {
        var all = await db.SiteVersions.Where(v => v.SiteId == site.Id).OrderByDescending(v => v.Id).ToListAsync(ct);
        var keep = all.Take(Kept).ToList();
        if (site.CurrentVersionId is int c && keep.All(v => v.Id != c) && all.FirstOrDefault(v => v.Id == c) is { } current) keep.Add(current);
        var gone = all.Except(keep).ToList();
        if (gone.Count == 0) return;
        db.SiteVersions.RemoveRange(gone);
        await db.SaveChangesAsync(ct);
        foreach (var sha in gone.Select(v => v.Sha).Distinct().Where(sha => keep.All(k => k.Sha != sha))) TryDeleteFile(TarOf(site.Id, sha));
    }

    // ---- Changes ----

    /// <summary>The site serves an earlier version of its files again (one Gitberth still keeps). Returns why it can't, or null.</summary>
    public async Task<string?> RollBackAsync(string name, int versionId, CancellationToken ct = default)
    {
        if (Refused(Security.Act.ChangeApps) is { } refused) return refused;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var site = await db.Sites.FirstOrDefaultAsync(s => s.Name == name, ct);
            if (site is null) return $"There's no site called {name}.";
            var version = await db.SiteVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId && v.SiteId == site.Id, ct);
            if (version is null) return "That version isn't kept any more.";
            if (site.CurrentVersionId == version.Id) return null;
            var tar = TarOf(site.Id, version.Sha);
            if (!File.Exists(tar)) return "That version's files aren't here any more.";
            var before = site.CurrentVersionId;
            site.CurrentVersionId = version.Id;
            site.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            Tell();
            var placed = await PutFilesAsync(site.Name, version.Sha, tar, SiteDomains.Of(site.Domain, await DomainsAsync(ct)) ?? "", ct);
            audit?.Record(new Audit.AuditEntry("site.rollback", $"Rolled the site {site.Name} back to {version.FileName} ({UploadArchives.Short(version.Sha)}, {Format(version.CreatedAt)}).")
            {
                Target = site.Name,
                Changes = [new("Version", before?.ToString(CultureInfo.InvariantCulture), UploadArchives.Short(version.Sha))],
            });
            return placed is null ? null : "It's set to that version, but Gitberth's edge doesn't have it yet: " + placed;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A site (of files, or an app's) takes another name: the old address stops answering at once. Returns why it can't, or null.</summary>
    public async Task<string?> RenameAsync(string name, string newName, CancellationToken ct = default)
    {
        if (Refused(Security.Act.ChangeApps) is { } refused) return refused;
        var list = await DomainsAsync(ct);
        bool app;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var site = await db.Sites.FirstOrDefaultAsync(s => s.Name == name, ct);
            if (site is null) return $"There's no site called {name}.";
            var under = SiteDomains.Of(site.Domain, list);
            newName = SiteNames.Normalize(newName, under);
            if (newName == name) return null;
            if (await NameProblemAsync(newName, site.Id, under, ct) is { } problem) return problem;
            site.Name = newName;
            site.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            Tell();
            app = site.AppId is not null;
            if (!app && await EdgeAsync(ct) is null && await files.RenameAsync(name, newName, ct) is { } why)
                logger.LogWarning("Couldn't rename {Old} to {New} in Gitberth's edge: {Why}", name, newName, why);
            audit?.Record(new Audit.AuditEntry("site.rename", $"Renamed the site {name} to {newName}.")
            {
                AppId = site.AppId, Target = newName, Changes = [new("Name", name, newName)],
            });
        }
        finally
        {
            _gate.Release();
        }
        if (app) await domains.SyncAsync(ct);
        else RequestKeep();
        return null;
    }

    /// <summary>
    /// A site goes: a site of files with every version Gitberth kept of it; an app's site name only (the app stays). Its
    /// address stops answering at once. Returns why it can't, or null.
    /// </summary>
    public async Task<string?> DeleteAsync(string name, CancellationToken ct = default) =>
        Refused(Security.Act.ChangeApps) ?? (await DeleteSiteAsync(name, null, ct)).Error;

    // A site goes, as DeleteAsync says. With expired: only when it says why for the row as it is now (null: it stays), and
    // the audit entry, by Gitberth, says its time to live was up.
    private async Task<(bool Gone, string? Error)> DeleteSiteAsync(string name, Func<SiteDefinition, string?>? expired, CancellationToken ct)
    {
        int? appId;
        int siteId;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var site = await db.Sites.FirstOrDefaultAsync(s => s.Name == name, ct);
            if (site is null) return (false, $"There's no site called {name}.");
            string? why = null;
            if (expired is not null && (why = expired(site)) is null) return (false, null);
            (appId, siteId) = (site.AppId, site.Id);
            db.Sites.Remove(site);
            await db.SaveChangesAsync(ct);
            if (appId is null)
            {
                if (await EdgeAsync(ct) is null && await files.RemoveAsync(name, ct) is { } failed)
                    logger.LogWarning("Couldn't remove {Site} from Gitberth's edge: {Why}", name, failed);
                TryDeleteDir(DirOf(siteId));
            }
            audit?.Record(why is not null
                ? new Audit.AuditEntry("site.expire", $"Deleted the site {name}: its time to live was up ({why}).") { Target = name, Actor = Audit.AuditActor.Gitberth }
                : new Audit.AuditEntry("site.delete", appId is null ? $"Deleted the site {name} and the versions Gitberth kept of it." : $"Took the site name {name} off its app.")
                {
                    AppId = appId, Target = name,
                });
        }
        finally
        {
            _gate.Release();
        }
        Tell();
        if (appId is not null) await domains.SyncAsync(ct);
        return (true, null);
    }

    /// <summary>
    /// Gives an app a site name (or a new one), so it's at name.example.net too: under <paramref name="domain"/>, or the one
    /// its name is under already (the default for a first one). Returns why it can't, or null.
    /// </summary>
    public async Task<string?> SetAppNameAsync(int appId, string input, string? domain = null, CancellationToken ct = default)
    {
        if (Refused(Security.Act.ChangeApps) is { } refused) return refused;
        var list = await DomainsAsync(ct);
        if (list.Count == 0) return "Sites have no domain yet: choose one in Settings › Sites first.";
        if (domain is not null && !list.Contains(domain)) return $"The sites don't live under {domain}: it's one of {string.Join(", ", list)}.";
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (app is null) return "That app no longer exists.";
            // An environment that lasts (staging) has an address of its own; a preview doesn't.
            if (app.IsPreview && !await db.Previews.AsNoTracking().AnyAsync(p => p.AppId == appId && p.Kind == PreviewKind.Environment, ct))
                return "A preview gets no site name of its own.";
            var site = await db.Sites.FirstOrDefaultAsync(s => s.AppId == appId, ct);
            domain ??= site is null ? list[0] : SiteDomains.Of(site.Domain, list)!;
            var name = SiteNames.Normalize(input, domain);
            if (await NameProblemAsync(name, site?.Id, domain, ct) is { } problem) return problem;
            var before = site?.Name;
            var beforeDomain = site is null ? null : SiteDomains.Of(site.Domain, list);
            if (before == name && beforeDomain == domain) return null;
            if (site is null) db.Sites.Add(new SiteDefinition { Name = name, AppId = appId, Domain = domain });
            else
            {
                site.Name = name;
                site.Domain = domain;
                site.UpdatedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
            audit?.Record(new Audit.AuditEntry("site.app", before is null ? $"Gave {app.Name} the site name {name}: {SiteNames.Address(name, domain)}."
                : $"Changed {app.Name}'s site name from {before}.{beforeDomain} to {name}.{domain}.")
            {
                AppId = app.Id, AppName = app.Name, Container = app.ContainerName, Target = name,
                Changes = [new("Site name", before is null ? null : $"{before}.{beforeDomain}", $"{name}.{domain}")],
            });
        }
        finally
        {
            _gate.Release();
        }
        Tell();
        await domains.SyncAsync(ct);
        return null;
    }

    /// <summary>Takes an app's site name off it. Returns why it can't, or null.</summary>
    public async Task<string?> RemoveAppNameAsync(int appId, CancellationToken ct = default)
    {
        if (Refused(Security.Act.ChangeApps) is { } refused) return refused;
        string? name;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            name = await db.Sites.AsNoTracking().Where(s => s.AppId == appId).Select(s => s.Name).FirstOrDefaultAsync(ct);
        return name is null ? null : await DeleteAsync(name, ct);
    }

    // ---- The edge's copy of the files ----

    // Why the edge can't take files now (it doesn't run with the sites' volume), or null when it can.
    private async Task<string?> EdgeAsync(CancellationToken ct) =>
        await files.ReadyAsync(ct) ? null : "Gitberth's edge isn't running with the sites yet: it is once the sites' route works (the Sites page says what's missing).";

    private async Task<string?> PutFilesAsync(string name, string sha, string tar, string domain, CancellationToken ct) =>
        await EdgeAsync(ct) ?? await files.PutAsync(name, sha, tar, domain, ct);

    /// <summary>Asks the keeper to check the edge's copy of the sites soon (after a change, or when the edge is made again).</summary>
    public void RequestKeep()
    {
        Interlocked.Exchange(ref _keepAgain, 1);
        _ = Task.Run(async () =>
        {
            try
            {
                await KeepAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Checking the sites' files in Gitberth's edge failed");
            }
        });
    }

    /// <summary>
    /// The edge's copy of the sites made to match Gitberth's: each site of files has the version it serves in place (put
    /// there again from its kept tar when it's missing or another), and a folder no site has goes. Nothing while the edge
    /// doesn't run with the sites' volume. Returns how many it put in place and removed.
    /// </summary>
    public async Task<(int Put, int Removed)> KeepAsync(CancellationToken ct = default)
    {
        if (!await _keeping.WaitAsync(0, ct))
        {
            Interlocked.Exchange(ref _keepAgain, 1);
            return (0, 0);
        }
        try
        {
            var put = 0;
            var removed = 0;
            // Asked again while it ran: once more, with what changed meanwhile.
            do
            {
                Volatile.Write(ref _keepAgain, 0);
                var (p, r) = await KeepOnceAsync(ct);
                put += p;
                removed += r;
            }
            while (Volatile.Read(ref _keepAgain) == 1);
            return (put, removed);
        }
        finally
        {
            _keeping.Release();
        }
    }

    private async Task<(int Put, int Removed)> KeepOnceAsync(CancellationToken ct)
    {
        var list = await DomainsAsync(ct);
        if (list.Count == 0 || await EdgeAsync(ct) is not null) return (0, 0);
        if (await files.ListAsync(ct) is not { } there)
        {
            logger.LogWarning("Couldn't read the sites in Gitberth's edge");
            return (0, 0);
        }
        List<(string Name, int Id, string Sha, string Domain)> wanted;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var rows = await db.Sites.AsNoTracking().Where(s => s.AppId == null && s.CurrentVersionId != null)
                .Join(db.SiteVersions.AsNoTracking(), s => s.CurrentVersionId, v => (int?)v.Id, (s, v) => new { s.Name, s.Id, v.Sha, s.Domain })
                .ToListAsync(ct);
            wanted = rows.Select(x => (x.Name, x.Id, x.Sha, SiteDomains.Of(x.Domain, list)!)).ToList();
        }
        var put = 0;
        var removed = 0;
        // The sites whose files are in place but whose mark names another domain (or none, from before there were several).
        var marks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, id, sha, under) in wanted)
        {
            if (there.TryGetValue(name, out var folder) && folder.Link == SitesEdge.VersionDir(sha))
            {
                if (folder.Domain != under) marks[name] = under;
                continue;
            }
            var tar = TarOf(id, sha);
            if (!File.Exists(tar))
            {
                logger.LogWarning("The files of the site {Site} ({Sha}) aren't kept here any more, so Gitberth's edge can't have them", name, UploadArchives.Short(sha));
                continue;
            }
            await _gate.WaitAsync(ct);
            try
            {
                if (await PutFilesAsync(name, sha, tar, under, ct) is { } why) logger.LogWarning("Couldn't put the files of {Site} in Gitberth's edge: {Why}", name, why);
                else put++;
            }
            finally
            {
                _gate.Release();
            }
        }
        var names = wanted.Select(w => w.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in there.Keys.Where(n => !names.Contains(n) && SiteNames.Problem(n) is null))
        {
            await _gate.WaitAsync(ct);
            try
            {
                // Looked at again under the lock: a site made meanwhile keeps its folder.
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                if (await db.Sites.AsNoTracking().AnyAsync(s => s.Name == name && s.AppId == null, ct)) continue;
                if (await files.RemoveAsync(name, ct) is null) removed++;
            }
            finally
            {
                _gate.Release();
            }
        }
        if (marks.Count > 0)
        {
            await _gate.WaitAsync(ct);
            try
            {
                // Under the lock, as the sites are now: one moved meanwhile was marked by the move.
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var now = await db.Sites.AsNoTracking().Where(s => s.AppId == null).Select(s => new { s.Name, s.Domain }).ToListAsync(ct);
                var fresh = now.Where(s => marks.TryGetValue(s.Name, out var d) && SiteDomains.Of(s.Domain, list) == d).ToDictionary(s => s.Name, s => marks[s.Name], StringComparer.Ordinal);
                if (await files.MarkAsync(fresh, ct) is { } why) logger.LogWarning("Couldn't mark the sites in Gitberth's edge with their domains: {Why}", why);
                else if (fresh.Count > 0) logger.LogInformation("Marked {Count} site(s) in Gitberth's edge with their domains", fresh.Count);
            }
            finally
            {
                _gate.Release();
            }
        }
        if (put + removed > 0) logger.LogInformation("Gitberth's edge has the sites' files again: {Put} put in place, {Removed} removed", put, removed);
        return (put, removed);
    }

    // ---- Small things ----

    private static string Format(DateTime at) => at.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Couldn't remove {File}", path);
        }
    }

    private void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Couldn't remove {Folder}", path);
        }
    }
}
