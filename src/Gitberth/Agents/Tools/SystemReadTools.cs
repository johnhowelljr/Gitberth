using System.ComponentModel;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Notifications;
using Gitberth.Public;
using Gitberth.Services;
using Gitberth.Templates;
using Gitberth.Uptime;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Gitberth.Agents.Tools;

/// <summary>
/// What a person sees across the host: its health, every domain, uptime and the status page, the audit log, databases,
/// updates waiting, the images on it, Docker Hub's search and an image's tags (as New app shows them), and Gitberth's own
/// settings (never a secret). Every tool here reads; none changes anything.
/// </summary>
[McpServerToolType]
public sealed class SystemReadTools(AgentContext ctx, AppCatalog catalog, Engines.HomeEngine home, ContainerStatsCollector stats, ImageService images,
    DomainService domains, UptimeMonitor uptime, UptimeStore uptimeStore, UptimeSettings uptimeSettings, StatusPage statusPage, AuditLog audit,
    AuditSettings auditSettings, DatabaseService databases, DatabaseServers servers, NotificationSettings notifications, SettingsService settings,
    IDbContextFactory<GitberthDb> dbFactory, GitberthOptions options, TemplateCatalog templates, AttentionBoard attention, Git.GitHostStore? gitHosts = null,
    StorageServer? storage = null, MySqlServers? mysqlServers = null, MongoServers? mongoServers = null)
{
    [McpServerTool(Name = "get_health", Title = "Get the host's health", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("How this host is doing: the Docker engine (version, CPUs, memory), the disk Docker uses, Gitberth's version, " +
        "and the problems worth knowing about now: apps crashed, unhealthy, missing or down, deploys failing, a full disk, " +
        "and what the dashboard's banners warn about.")]
    public async Task<object> GetHealth(CancellationToken ct = default)
    {
        // This host's Docker engine.
        var info = await home.Cli.GetInfoAsync(ct);
        var snapshot = stats.Current;
        var disk = images.Disk();
        var list = await catalog.ListAsync(await ctx.LanHostAsync(ct), ct);
        var problems = new List<string>();
        if (info.ServerVersion is null) problems.Add($"Docker isn't reachable: {info.Error}");
        if (list.DockerError is { } dockerError) problems.Add($"Apps couldn't all be read from Docker: {dockerError}");
        foreach (var a in list.Apps)
        {
            if (a.State is AppState.Crashed or AppState.Unhealthy or AppState.Missing or AppState.Dead or AppState.NeedsDecision or AppState.Renamed or AppState.Degraded)
                problems.Add($"{a.Title} ({a.Key}): {a.StateText}");
            if (a.AppId is int id && uptime.For(id) is { Status: UptimeStatus.Down } down)
                problems.Add($"{a.Title} is down from outside since {down.Open?.Started:u}: {down.Open?.Cause ?? down.Last?.Problem}");
        }
        // A low disk is the disk cleanup's: its banner's line comes with the others below.
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var since = DateTime.UtcNow.AddHours(-24);
            var failed = await db.Deployments.AsNoTracking().Where(d => d.Status == DeployStatus.Failed && d.FinishedAt >= since).CountAsync(ct);
            if (failed > 0) problems.Add($"{failed} deploy{(failed == 1 ? "" : "s")} failed in the last 24 hours (list_deployments has them).");
        }
        // What the dashboard's banners say from Warn up (Gitberth's own jobs keep them), dismissed or not.
        problems.AddRange(attention.Problems);
        var cleaned = Disk.DiskState.Parse(await settings.GetAsync(SettingKeys.DiskState, ct)).LastResult;
        return new
        {
            gitberth = new { version = AppVersion.Display, data_folder = options.DataDir },
            docker = new { server_version = info.ServerVersion, client_version = info.ClientVersion, error = info.Error },
            host = snapshot.Host is { } h ? new { name = h.Name, cpus = h.Cpus, memory_mb = (long)(h.MemoryBytes / 1024 / 1024) } : null,
            disk = disk.Known
                ? new
                {
                    free_gb = Gb(disk.FreeBytes), total_gb = Gb(disk.TotalBytes),
                    // Under the first a warning; under the second Gitberth pulls no image.
                    warn_below_gb = Gb(disk.WarnBelow), refuse_below_gb = Gb(disk.RefuseBelow),
                    last_cleanup = cleaned is { } c ? new { at = c.At, by = c.By, freed_gb = Gb(c.Freed) } : null,
                } : null,
            apps = new
            {
                total = list.Apps.Count,
                running = list.Apps.Count(a => a.Running),
                stopped = list.Apps.Count(a => a.State == AppState.Stopped),
            },
            containers_sampled_at = snapshot.SampledAt,
            problems,
        };
    }

    [McpServerTool(Name = "list_domains", Title = "List domains", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("The domains apps are served on through the Cloudflare Tunnel: which app, main or not, protected by Cloudflare Access or not. " +
        "Name an app to have each of its domains checked as its Domains card does (working or not, and why).")]
    public async Task<object> ListDomains(
        [Description("Only this app's domains, checked live: its key, name or number. Leave out for every domain.")] string? app = null,
        CancellationToken ct = default)
    {
        var enabled = await domains.EnabledAsync(ct);
        if (app is not null)
        {
            var view = await ctx.AppAsync(app, ct);
            if (view.Summary.AppId is not int id) return new { enabled, app = view.Summary.Title, domains = Array.Empty<object>() };
            var overview = await domains.GetOverviewAsync(id, ct);
            return new
            {
                enabled = overview.Enabled,
                app = view.Summary.Title,
                problem = overview.Problem,
                protection_problem = overview.ProtectionProblem,
                vercel_rules_on_domains = overview.EdgeRules && overview.EdgeRefused is null ? true : (bool?)null,
                vercel_rules_refused = overview.EdgeRefused,
                domains = overview.Domains.Select(d => new
                {
                    hostname = d.Hostname, working = d.Working, summary = d.Summary, warning = d.Warning,
                    main = d.Main ? true : (bool?)null, @protected = d.Protected ? true : (bool?)null, down_page = d.DownPage ? true : (bool?)null,
                    redirect_from = d.TwinOn ? d.Twin : null, redirect = d.TwinOn ? d.TwinSummary : null,
                }).ToList(),
            };
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Domains.AsNoTracking().OrderBy(d => d.Hostname).ToListAsync(ct);
        var ids = rows.Select(d => d.AppId).ToHashSet();
        var apps = await db.Apps.AsNoTracking().Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, ct);
        return new
        {
            enabled,
            webhook_host = await domains.WebhookHostAsync(ct),
            domains = rows.Select(d => new
            {
                hostname = d.Hostname,
                app = apps.GetValueOrDefault(d.AppId)?.Name,
                app_key = apps.GetValueOrDefault(d.AppId)?.ContainerName,
                main = d.Main ? true : (bool?)null,
                @protected = d.Protected ? true : (bool?)null,
                redirect_from = d.RedirectTwin ? DomainService.TwinOf(d.Hostname) : null,
                preview = apps.GetValueOrDefault(d.AppId)?.IsPreview == true ? true : (bool?)null,
            }).ToList(),
        };
    }

    [McpServerTool(Name = "get_uptime", Title = "Get uptime", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("Uptime checks, as the app's Uptime card shows them: up or down now, the last check, uptime over 24 hours, 7 and 30 days, and incidents. " +
        "Without an app: every app's state now and the public status page's data (when it's on).")]
    public async Task<object> GetUptime(
        [Description("The app: its key, name or number. Leave out for every app and the status page.")] string? app = null,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (app is not null)
        {
            var view = await ctx.AppAsync(app, ct);
            var id = view.Summary.AppId ?? throw ToolError.Conflict($"{view.Summary.Title} isn't checked: it has nothing stored in Gitberth yet.");
            var hours = await uptimeStore.HoursAsync([id], now.AddDays(-30), ct);
            double? Over(TimeSpan window)
            {
                var from = UptimeStore.HourOf(now - window);
                var inWindow = hours.Where(h => h.Hour >= from).ToList();
                var checks = inWindow.Sum(h => h.Checks);
                return checks == 0 ? null : Math.Round(100.0 * inWindow.Sum(h => h.Ups) / checks, 3);
            }
            var incidents = await uptimeStore.IncidentsAsync(id, now.AddDays(-30), ct);
            return new
            {
                app = view.Summary.Title,
                now = AppReadTools.UptimeOut(uptime.For(id)),
                interval_seconds = await uptime.IntervalAsync(ct),
                uptime_24h = Over(TimeSpan.FromHours(24)),
                uptime_7d = Over(TimeSpan.FromDays(7)),
                uptime_30d = Over(TimeSpan.FromDays(30)),
                incidents = incidents.OrderByDescending(i => i.Started).Take(20)
                    .Select(i => new { started = i.Started, ended = i.Ended, minutes = Math.Round(i.Duration(now).TotalMinutes, 1), cause = i.Cause }).ToList(),
            };
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Apps.AsNoTracking().Where(a => a.ParentAppId == null).OrderBy(a => a.Name).ToListAsync(ct);
        var page = await statusPage.BuildAsync(ct);
        return new
        {
            apps = rows.Select(a => (a, u: uptime.For(a.Id))).Select(x => new
            {
                app = x.a.Name, key = x.a.ContainerName, status = x.u.Status.ToString(), address = x.u.Address, why = x.u.Why, down_since = x.u.Open?.Started,
            }).ToList(),
            status_page = page is null ? null : new
            {
                title = page.Title,
                overall = page.Overall.ToString(),
                apps = page.Apps.Select(a => new { name = a.Name, state = a.State.ToString(), uptime_90d = a.Uptime90 is double u ? Math.Round(u, 3) : (double?)null, response_ms = a.ResponseMs }).ToList(),
                incidents = page.Incidents.Select(i => i.Summary).ToList(),
            },
        };
    }

    [McpServerTool(Name = "query_audit_log", Title = "Query the audit log", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("The audit log: every change to this Gitberth, who made it (a person, a token, a hook, GitHub or GitLab, Gitberth itself, or something outside Gitberth), " +
        "how and with what outcome, newest first, with the same filters as its page. Page with before_id (the last id you got).")]
    public async Task<object> QueryAuditLog(
        [Description("How far back: day, week (default), month or all.")] string? range = null,
        [Description("Who made the changes, as kind:name, like User:admin, ApiToken:my-agent, DeployHook:cms, GitHub:GitHub, GitLab:GitLab, Docker:outside Gitberth.")] string? who = null,
        [Description("Only this app's entries: its key, name or number.")] string? app = null,
        [Description("Only one part: apps, deploys, domains, settings, signins or outside (Docker changes made outside Gitberth).")] string? area = null,
        [Description("Only entries that ended so: succeeded, failed or denied.")] string? outcome = null,
        [Description("Words in the summary, the target, the actor, the app or the action.")] string? text = null,
        [Description("How many entries (1 to 500). Default 50.")] int limit = 50,
        [Description("For the next page: only entries numbered below this one.")] long? before_id = null,
        CancellationToken ct = default)
    {
        string? container = null;
        int? appId = null;
        if (app is not null)
        {
            var view = await ctx.AppAsync(app, ct);
            (container, appId) = (view.Summary.Container, view.Summary.AppId);
        }
        var filter = AuditFilter.Parse(range, who, container, area, outcome, text);
        var query = filter.ToQuery(DateTime.UtcNow, Math.Clamp(limit, 1, 500), appId) with { BeforeId = before_id };
        var page = await audit.QueryAsync(query, ct);
        return new
        {
            entries = page.Entries.Select(e => new
            {
                id = e.Id,
                at = e.At,
                who = AuditActors.Describe(e.Actor),
                who_kind = e.Actor.Kind.ToString(),
                via = e.Actor.Via.ToString(),
                ip = e.Actor.Ip,
                action = e.Action,
                outcome = e.Outcome.ToString(),
                summary = e.Summary,
                app = e.AppName,
                app_key = e.Container,
                target = e.Target,
                changes = e.Changes.Count == 0 ? null : e.Changes.Select(c => new { field = c.Field, from = c.From, to = c.To }).ToList(),
                deployment_id = e.DeploymentId,
            }).ToList(),
            more = page.More,
            next_before_id = page.More && page.Entries.Count > 0 ? page.Entries[^1].Id : (long?)null,
        };
    }

    [McpServerTool(Name = "list_databases", Title = "List databases", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("Apps' databases (Postgres, MySQL, MariaDB and MongoDB databases, Redis and file storage that Gitberth made or took over): kind, server, name (file storage: its bucket), " +
        "the variable their connection string is set in, and size (file storage: its files and how many, and whether anyone can read them, at public_url). " +
        "Never a connection string, a password or a key. Without an app: the Postgres, MySQL, MariaDB and MongoDB servers on this host, the file storage server and every app's databases.")]
    public async Task<object> ListDatabases(
        [Description("Only this app's databases: its key, name or number.")] string? app = null,
        CancellationToken ct = default)
    {
        if (app is not null)
        {
            var view = await ctx.AppAsync(app, ct);
            if (view.Summary.AppId is not int id) return new { app = view.Summary.Title, databases = Array.Empty<object>() };
            var rows = await databases.ListAsync(id, sizes: true, ct);
            return new
            {
                app = view.Summary.Title,
                databases = rows.Select(d => new
                {
                    id = d.Id, kind = d.Kind.ToString(), server = d.Server, name = d.Name, variable = d.Variable,
                    size_mb = d.SizeBytes is long b ? Math.Round(b / 1024.0 / 1024, 1) : (double?)null,
                    made_by_gitberth = d.Created, problem = d.Problem,
                    files = d.Kind == DatabaseKind.Storage ? d.Files : null,
                    variables = d.Kind == DatabaseKind.Storage ? Databases.StorageServer.VariableNames : null,
                    @public = d.Kind == DatabaseKind.Storage ? d.Public : (bool?)null,
                    public_url = d.Kind == DatabaseKind.Storage && d.Public ? d.PublicUrl : null,
                }).ToList(),
            };
        }
        var list = await servers.ListAsync(ct);
        var chosen = (await servers.DefaultAsync(list, ct))?.Container;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var all = await db.ManagedDatabases.AsNoTracking().OrderBy(d => d.AppId).ThenBy(d => d.Id).ToListAsync(ct);
        var ids = all.Select(d => d.AppId).ToHashSet();
        var names = await db.Apps.AsNoTracking().Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        var files = storage is null ? null : await storage.ViewAsync(ct);
        var mysqlList = mysqlServers is null ? [] : await mysqlServers.ListAsync(null, ct);
        var mysqlChosen = mysqlServers is null ? [] : new[] { (await mysqlServers.DefaultAsync(DatabaseKind.MySql, mysqlList, ct))?.Container, (await mysqlServers.DefaultAsync(DatabaseKind.MariaDb, mysqlList, ct))?.Container };
        var mongoList = mongoServers is null ? [] : await mongoServers.ListAsync(ct);
        var mongoChosen = mongoServers is null ? null : (await mongoServers.DefaultAsync(mongoList, ct))?.Container;
        return new
        {
            servers = list.Select(s => new
            {
                container = s.Container, image = s.Image, alias = s.Alias, running = s.Running, version = s.Version, usable = s.Usable,
                @default = s.Container == chosen ? true : (bool?)null, problem = s.Problem,
            }).ToList(),
            mysql_servers = mysqlList.Select(s => new
            {
                container = s.Container, kind = s.KindText, image = s.Image, alias = s.Alias, running = s.Running, version = s.Version, usable = s.Usable,
                @default = mysqlChosen.Contains(s.Container) ? true : (bool?)null, problem = s.Problem,
            }).ToList(),
            mongodb_servers = mongoList.Select(s => new
            {
                container = s.Container, image = s.Image, alias = s.Alias, running = s.Running, version = s.Version, usable = s.Usable,
                @default = s.Container == mongoChosen ? true : (bool?)null, problem = s.Problem,
            }).ToList(),
            // The file storage server, once it was ever made: where apps reach it, what it holds, and buckets no app has any more.
            file_storage = files is not { Made: true } && files?.Endpoint is null ? null : new
            {
                container = StorageServer.Container, image = StorageServer.ImageText, running = files!.Running, endpoint = files.Endpoint, buckets = files.Buckets,
                size_mb = files.Usage is { } u ? Math.Round(u.Bytes / 1024.0 / 1024, 1) : (double?)null, files = files.Usage?.Files,
                kept = files.Kept.Select(k => new { bucket = k.Name, size_mb = Math.Round(k.Bytes / 1024.0 / 1024, 1), files = k.Files }).ToList(),
                problem = files.Problem,
            },
            databases = all.Select(d => new
            {
                id = d.Id, app = names.GetValueOrDefault(d.AppId), app_id = d.AppId, kind = d.Kind.ToString(), server = d.Server, name = d.Name, variable = d.Variable,
            }).ToList(),
        };
    }

    [McpServerTool(Name = "list_updates", Title = "List updates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("Apps that run a registry's image, and whether a newer image is waiting for each, as Gitberth last checked (check_updates asks the registry again; apply_update updates one).")]
    public async Task<object> ListUpdates(CancellationToken ct = default)
    {
        var list = await catalog.ListAsync(await ctx.LanHostAsync(ct), ct);
        return new
        {
            apps = list.Apps.Where(a => a.Update is not null).Select(a => new
            {
                key = a.Key, name = a.Title, image = a.Image, available = a.Update!.Available, text = a.Update.Text, checked_at = a.Update.CheckedAt, error = a.Update.Error,
            }).ToList(),
        };
    }

    [McpServerTool(Name = "list_images", Title = "List images", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("The images on this host with a name, newest first, as New app's local images list them: tags, size, age, how many containers use each, " +
        "and whether Gitberth built it (a Git app's build).")]
    public async Task<object> ListImages(
        [Description("Only images whose tag contains this text (case-insensitive).")] string? filter = null,
        CancellationToken ct = default)
    {
        var list = await images.ListLocalAsync(ct);
        return new
        {
            images = list.Where(i => string.IsNullOrWhiteSpace(filter) || i.Tags.Any(t => t.Contains(filter, StringComparison.OrdinalIgnoreCase))).Select(i => new
            {
                id = i.Id.StartsWith("sha256:", StringComparison.Ordinal) && i.Id.Length > 19 ? i.Id[7..19] : i.Id,
                tags = i.Tags,
                created = i.Created,
                size_mb = Math.Round(i.SizeBytes / 1024.0 / 1024, 1),
                containers = i.Containers,
                built_by_gitberth = i.BuiltByGitberth ? true : (bool?)null,
            }).ToList(),
        };
    }

    [McpServerTool(Name = "search_images", Title = "Search Docker Hub", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [ToolAccess(ApiAccess.Read)]
    [Description("Searches Docker Hub as New app does, anonymously, in Docker Hub's order (at most 25): each image's name as it's pulled, its badge " +
        "(official, verified_publisher or sponsored_oss), description, stars, pulls, when it was updated, its architectures, and fits_host (false when " +
        "Docker Hub lists no image for this host's architecture). basic is true when only Docker Hub's basic search answered (official images marked, " +
        "no dates or architectures). When Docker Hub can't be searched, problem and message say why (retry_at: when it may be asked again); typing " +
        "a full image name still works. list_image_tags lists an image's tags.")]
    public async Task<object> SearchImages(
        [Description("What to search for, 2 to 100 characters: a name or a word, like postgres or nginx.")] string query,
        CancellationToken ct = default)
    {
        var text = query?.Trim() ?? "";
        if (text.Length is < 2 or > 100) throw new ToolError("query is 2 to 100 characters: a name or a word, like postgres.");
        var found = await images.SearchAsync(text, ct);
        return new
        {
            query = found.Query,
            total = found.Total,
            basic = found.Basic,
            images = found.Results.Select(i => new
            {
                name = i.Name,
                badge = BadgeName(i.Badge),
                description = i.Description.Length == 0 ? null : i.Description,
                stars = i.Stars,
                pulls = i.Pulls,
                pulls_text = i.PullsText,
                updated = i.Updated,
                architectures = i.Architectures.Count == 0 ? null : i.Architectures,
                fits_host = i.FitsHost,
            }).ToList(),
            problem = ProblemName(found.Problem),
            message = found.Message,
            retry_at = found.RetryAt,
        };
    }

    [McpServerTool(Name = "list_image_tags", Title = "List an image's tags", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [ToolAccess(ApiAccess.Read)]
    [Description("An image's tags as New app's tag picker ranks them, newest stable first: from Docker Hub (with push dates, sizes and platforms), " +
        "or any registry's own tag list (anonymously, or with the sign-in saved for it in Settings › Registries; no dates there, and floating tags " +
        "inferred from their names). Each row is one image: its tag in the variant asked for, the floating tags that follow it now (1.31 and latest " +
        "for 1.31.2), and also its tags in other variants. variants lists the variant chips (\"\" is the plain one); recommended is the newest stable " +
        "row for this host, and default_tag the tag New app preselects (one part shorter: 1.31, so patch releases arrive as updates and majors don't). " +
        "Channels that name no version (bookworm, nightly), other schemes and unparsed names are in other. Signatures, commit and CI tags, single-arch " +
        "copies and other OSes' tags are left out. When the tags can't be listed, problem and message say why. update_app_settings image changes an app's tag.")]
    public async Task<object> ListImageTags(
        [Description("The image, like nginx, nginx:1.27, louislam/uptime-kuma or ghcr.io/owner/app; a tag or digest only picks the variant.")] string image,
        [Description("The variant: a name variants lists (alpine), \"\" or standard for the plain one, or all. Leave out for the image's own (its tag's), else the default.")]
        string? variant = null,
        [Description("Include pre-releases (rc, beta, alpha, nightly…), marked.")] bool pre_releases = false,
        [Description("Only tags containing this text (any case), in every variant, pre-releases included.")] string? filter = null,
        [Description("Docker Hub: how many pages of 100 tags to read, newest push first (1 to 10). Default 3.")] int pages = 3,
        [Description("How many rows to return (1 to 200). Default 30.")] int limit = 30,
        CancellationToken ct = default)
    {
        var text = image?.Trim() ?? "";
        if (ImageReference.Parse(text) is not { } reference) throw new ToolError(ImageService.NotAReference(text));
        if (pages is < 1 or > 10) throw new ToolError("pages is between 1 and 10.");
        if (limit is < 1 or > 200) throw new ToolError("limit is between 1 and 200.");
        var list = await images.TagsAsync(text, pages: pages, ct: ct);
        var defaultFamily = list.Families.FirstOrDefault(f => f.Default)?.Name ?? "";
        string? family;
        if (variant is null) family = reference.Tag is { } tag ? TagViews.FamilyOf(list, tag) ?? defaultFamily : defaultFamily;
        else if (variant.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)) family = null;
        else
        {
            // A chip's name; "" or standard for the plain one; or any variant a row has (alpine3.24 of nginx, which has no chip).
            var wanted = variant.Trim();
            family = list.Families.FirstOrDefault(f => f.Name == wanted)?.Name
                ?? (wanted.Length == 0 || wanted.Equals("standard", StringComparison.OrdinalIgnoreCase) ? ""
                    : list.Versions.Any(r => r.Families.Contains(wanted)) || list.Problem != LookupProblem.None ? wanted
                    : throw new ToolError($"{list.Image} has no variant {wanted}: its variants are " +
                        $"{string.Join(", ", list.Families.Select(f => f.Name.Length == 0 ? "\"\" (standard)" : f.Name))}, or all."));
        }
        var choices = TagViews.For(list, family, pre_releases, filter);
        return new
        {
            image = list.Image,
            registry = list.Registry,
            dates = list.Dates,
            default_variant = defaultFamily,
            variant = family ?? "all",
            variants = list.Families.Select(f => new { name = f.Name, label = f.Label, rows = f.Rows }).ToList(),
            recommended = list.Recommended is { } recommended ? Recommended(list, recommended, defaultFamily) : null,
            default_tag = list.Default,
            tags = choices.Take(limit).Select(c => Row(c.Row, c.Tag, c.Follows, c.Recommended)).ToList(),
            more_rows = choices.Count > limit ? choices.Count - limit : (int?)null,
            other = string.IsNullOrWhiteSpace(filter) ? list.Other.Take(30).Select(r => Row(r, r.Tag, [], ReferenceEquals(r, list.Recommended))).ToList() : null,
            read = list.Read,
            total = list.Total,
            more = list.More,
            problem = ProblemName(list.Problem),
            message = list.Message,
            retry_at = list.RetryAt,
        };
    }

    // A row as list_image_tags gives it: its tag under the variant, the tags following it, and its other tags as "also".
    private static object Row(TagRow row, string tag, IReadOnlyList<string> follows, bool recommended)
    {
        var also = row.Also.Prepend(row.Tag).Where(t => t != tag && !follows.Contains(t)).ToList();
        return new
        {
            tag,
            version = row.Version,
            recommended = recommended ? true : (bool?)null,
            follows = follows.Count == 0 ? null : follows,
            also = also.Count == 0 ? null : also,
            pushed = row.Pushed,
            size_mb = row.Size is long bytes ? Math.Round(bytes / 1024.0 / 1024, 1) : (double?)null,
            pre_release = row.PreRelease ? true : (bool?)null,
            fits_host = row.FitsHost,
            platforms = row.Platforms.Count == 0 ? null : row.Platforms,
            inferred = row.Inferred ? true : (bool?)null,
        };
    }

    private static object Recommended(TagList list, TagRow row, string defaultFamily) =>
        new { tag = TagViews.View(list, row, defaultFamily).Tag, version = row.Version };

    private static string? BadgeName(HubBadge badge) => badge switch
    {
        HubBadge.Official => "official",
        HubBadge.VerifiedPublisher => "verified_publisher",
        HubBadge.SponsoredOss => "sponsored_oss",
        _ => null,
    };

    private static string? ProblemName(LookupProblem problem) => problem switch
    {
        LookupProblem.None => null,
        LookupProblem.NotFound => "not_found",
        LookupProblem.NeedsSignIn => "needs_sign_in",
        LookupProblem.Unreachable => "unreachable",
        LookupProblem.RateLimited => "rate_limited",
        _ => "failed",
    };

    [McpServerTool(Name = "list_templates", Title = "List app templates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("Gitberth's app templates, as New app's Templates gallery shows them: what each one is, what it needs (a Postgres server, Redis, memory), " +
        "and the inputs create_app takes for it (source template). The secrets it gets are made when it's installed, and never shown.")]
    public Task<object> ListTemplates(
        [Description("Only templates with every word of this in their name, description, category or id (any case).")] string? query = null,
        [Description("Only this category, like Monitoring (categories lists them).")] string? category = null)
    {
        string? chosen = null;
        if (!string.IsNullOrWhiteSpace(category))
            chosen = templates.Categories.FirstOrDefault(c => string.Equals(c, category.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolError($"There's no category {category.Trim()}: they're {string.Join(", ", templates.Categories)}.");
        return Task.FromResult<object>(new
        {
            categories = templates.Categories,
            templates = templates.Search(query, chosen).Select(t => new
            {
                id = t.Id, name = t.Name, tagline = t.Tagline, description = t.Description, category = t.Category, website = t.Website, license = t.License,
                needs = new { databases = t.DatabasesText, postgres_server = t.NeedsPostgres ? true : (bool?)null, memory = t.MemoryText },
                web = new { service = t.Web.Service, port = t.Web.Port },
                services = t.Services,
                images = t.Images,
                latest_only = t.LatestOnly is not null ? true : (bool?)null,
                // Whoever opens it first sets it up: a domain at install goes behind Cloudflare Access, or waits until a person has.
                open_until_setup = t.OpenUntilSetup ? true : (bool?)null,
                inputs = t.Inputs.Select(i => new
                {
                    name = i.Name, label = i.Label, help = i.Help, kind = i.Kind.ToString().ToLowerInvariant(), required = i.Required, @default = i.Default,
                }).ToList(),
                generated_secrets = t.Secrets.Select(s => s.Name).ToList(),
            }).ToList(),
        });
    }

    // ---- (builder A) any Git host ----
    [McpServerTool(Name = "list_git_hosts", Title = "List the Git hosts", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("The Git hosts in Settings › Git hosts, besides GitHub and GitLab: Forgejo and Gitea instances (address, which of the two, version, " +
        "whose token), Bitbucket (user name, whose token), and plain Git servers (host name, user name for https, the public half of Gitberth's SSH " +
        "key and the pinned host keys' fingerprints). Whether a secret is saved, never the secret. create_app takes a repository on any of them, " +
        "and any other Git URL too.")]
    public async Task<object> ListGitHosts(CancellationToken ct = default)
    {
        var hosts = gitHosts is null ? [] : await gitHosts.ListAsync(ct);
        return new
        {
            hosts = hosts.Select(h => new
            {
                id = h.Id,
                kind = h.Kind switch { Git.GitHostKind.Gitea => (h.Flavor ?? "forgejo").ToLowerInvariant(), Git.GitHostKind.Bitbucket => "bitbucket", _ => "git" },
                address = h.Address,
                version = h.Version,
                username = h.Username,
                login = h.Login,
                secret_saved = h.HasSecret,
                ssh_public_key = h.SshPublicKey,
                host_keys = h.HostKeys.Count == 0 ? null : h.HostKeys.Select(k => new { host = Git.SshKeys.HostOf(k), type = Git.SshKeys.TypeOf(k), fingerprint = Git.SshKeys.Fingerprint(k) }).ToList(),
                commit_statuses = h.Kind == Git.GitHostKind.Plain ? (bool?)null : h.Statuses,
                pull_request_comments = h.Kind == Git.GitHostKind.Plain ? (bool?)null : h.Comments,
                checked_at = h.CheckedAt,
            }).ToList(),
        };
    }

    [McpServerTool(Name = "get_settings", Title = "Get Gitberth's settings", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Read)]
    [Description("Gitberth's own settings, as its Settings page shows them, without a secret: notifications (where to by name and kind only, and about what), " +
        "updates, domains, uptime checks and the status page, deploys, the audit log, and the version.")]
    public async Task<object> GetSettings(CancellationToken ct = default)
    {
        var status = await uptimeSettings.StatusAsync(ct);
        var window = await settings.GetAsync(UpdateWatcher.AutoWindowKey, ct) ?? "03:00-05:00";
        return new
        {
            version = AppVersion.Display,
            address = await ctx.RootAsync(ct),
            notifications = new
            {
                destinations = notifications.Destinations.Select(d => new { name = d.Name, kind = d.Kind.ToString() }).ToList(),
                events = NotificationSettings.Choosable.ToDictionary(e => e.ToString(), notifications.IsOn),
                previews = notifications.Previews,
            },
            updates = new
            {
                check_every_hours = await settings.GetIntAsync(UpdateWatcher.CheckHoursKey, 6, ct),
                automatic_window = window,
                time_zone = UpdateWatcher.ZoneName(),
                default_policy = await settings.GetAsync(UpdateWatcher.DefaultPolicyKey, ct) ?? UpdatePolicy.Notify.ToString(),
                // What a new build of a base image does for new Git and uploaded apps: Rebuild, Tell me or Off.
                default_base_images = BaseImageWords.Policy(await UpdateWatcher.DefaultBasePolicyAsync(settings, ct)),
            },
            domains = new
            {
                enabled = await domains.EnabledAsync(ct),
                cloudflare_token_saved = await domains.TokenSavedAsync(ct),
                cloudflare_token_expires = DayOf(await settings.GetAsync(Credentials.CredentialKeys.CloudflareTokenExpires, ct)),
                webhook_host = await domains.WebhookHostAsync(ct),
            },
            uptime = new { interval_seconds = await uptimeSettings.IntervalAsync(ct) },
            status_page = new { enabled = status.Enabled, title = status.Title, description = status.Description, apps = status.Apps, response_times = status.ResponseTimes, host = status.Host },
            deploys = new { check_for_commits_every_seconds = await settings.GetIntAsync(SettingKeys.WatchIntervalSeconds, RepoWatcher.DefaultIntervalSeconds, ct) },
            github = new
            {
                token_saved = await settings.GetAsync(SettingKeys.GitHubToken, ct) is not null,
                login = await settings.GetAsync(SettingKeys.GitHubLogin, ct),
                token_expires = DayOf(await settings.GetAsync(SettingKeys.GitHubTokenExpires, ct)),
                commit_statuses = await settings.GetAsync(SettingKeys.GitHubStatuses, ct) != "false",
                pull_request_comments = await settings.GetAsync(SettingKeys.GitHubComments, ct) != "false",
            },
            // Whether a token is saved and whose it is: never the token.
            gitlab = new
            {
                url = GitLabRepoRef.NormalizeInstance(await settings.GetAsync(SettingKeys.GitLabUrl, ct), out _) ?? GitLabRepoRef.DefaultInstance,
                token_saved = await settings.GetAsync(SettingKeys.GitLabToken, ct) is not null,
                login = await settings.GetAsync(SettingKeys.GitLabLogin, ct),
                scopes = await settings.GetAsync(SettingKeys.GitLabScopes, ct) is { Length: > 0 } scopes ? scopes.Split(',') : null,
                token_expires = DayOf(await settings.GetAsync(SettingKeys.GitLabTokenExpires, ct)),
                commit_statuses = await settings.GetAsync(SettingKeys.GitLabStatuses, ct) != "false",
                merge_request_comments = await settings.GetAsync(SettingKeys.GitLabComments, ct) != "false",
            },
            audit_log = new { retention_days = auditSettings.RetentionDays, record_outside_changes = auditSettings.RecordOutside },
            lan_address = await settings.GetAsync(SettingKeys.PublicHost, ct),
            network = options.Network,
        };
    }

    // GiB, to a tenth, as the disk's figures are given.
    private static double Gb(long bytes) => Math.Round(bytes / 1024.0 / 1024 / 1024, 1);

    // A token's expiry as its service said it, as a day (2026-12-01); null when it doesn't expire or that isn't known.
    private static string? DayOf(string? saved) =>
        DateTimeOffset.TryParse(saved, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? at.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : null;
}
