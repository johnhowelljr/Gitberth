using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Domains;
using Gitberth.Engines;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Diagnosis;

/// <summary>
/// What's wrong with an app, how to fix it, and the fix itself when it's asked for. It reads the log of a deploy that
/// failed, or the output of a container that doesn't stay up, with the app's settings (<see cref="DiagnosisRules"/>). A fix
/// changes the settings the way a person would, on the same pages' services, so it's checked, audited and undone like any
/// other change; then it deploys the app once.
/// </summary>
public sealed class AppDoctor(IDbContextFactory<GitberthDb> dbFactory, GitberthOptions options, AppCatalog catalog, AppSettingsService settings, AppActions actions,
    AppService apps, DatabaseService databases, ReleaseCommands release, DomainService domains, SettingsService store, HomeEngine home, VolumeKeeper volumes,
    ILogger<AppDoctor> logger)
{
    // How much of a log is read: a build's own output can be long, and what stopped it is near its end.
    private const int LogLines = 4000;

    private const int OutputLines = 200;

    // ---- What's wrong ----

    /// <summary>What a finished deploy's log says is wrong; null when it isn't there, still runs, or worked.</summary>
    public async Task<AppFindings?> OfDeployAsync(int deploymentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var dep = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deploymentId, ct);
        if (dep is not { Status: DeployStatus.Failed or DeployStatus.RolledBack }) return null;
        var key = await db.Apps.AsNoTracking().Where(a => a.Id == dep.AppId).Select(a => a.Container ?? "gb-" + a.Slug).FirstOrDefaultAsync(ct);
        if (key is null) return null;
        // Only the last deploy's findings are about the app as it is now.
        var later = await db.Deployments.AsNoTracking().Where(d => d.AppId == dep.AppId && d.Id > dep.Id && d.Status != DeployStatus.Skipped && d.Status != DeployStatus.Cancelled)
            .OrderByDescending(d => d.Id).Select(d => (int?)d.Id).FirstOrDefaultAsync(ct);
        return await ReadAsync(key, dep, later, ct);
    }

    /// <summary>
    /// What's wrong with an app now: its last deploy, when that failed; else its container's output, when it doesn't stay
    /// up; else what its settings and its container's files say while it runs. Null when there's no such app.
    /// </summary>
    public async Task<AppFindings?> OfAppAsync(string key, CancellationToken ct = default)
    {
        if (await catalog.GetAsync(key, options.PublicHost ?? "", ct) is not { } view) return null;
        if (view.Summary.System) return null;
        var app = view.Summary;
        if (view.Row is { } row)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var last = await db.Deployments.AsNoTracking().Where(d => d.AppId == row.Id && d.Status != DeployStatus.Skipped && d.Status != DeployStatus.Cancelled)
                .OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct);
            // A deploy under way: what's wrong is about to change.
            if (last is { IsActive: true } or { Status: DeployStatus.RollingOut }) return new AppFindings(app.Key, null, "", []);
            if (last is { Status: DeployStatus.Failed or DeployStatus.RolledBack }) return await ReadAsync(app.Key, last, null, ct);
        }
        // Docker's own words when it couldn't start it: a port something has, a command that isn't in the image.
        var refused = view.Details is { Running: false } ? ContainerPorts.Str(view.Inspect?["State"], "Error") : null;
        var stopped = app.State is AppState.Crashed or AppState.Restarting or AppState.Dead || view.Details is { Running: false, OomKilled: true };
        var ended = refused is { Length: > 0 } ? refused : !stopped || view.Details is not { } d ? null
            : d.OomKilled ? "The container ran out of memory." : $"The container exited (code {d.ExitCode.ToString(CultureInfo.InvariantCulture)}).";
        var down = stopped || ended is not null || app.State == AppState.Unhealthy;
        if (!down && !app.Running) return new AppFindings(app.Key, null, "", []);
        var log = LogText.Empty;
        if (down && app.Engine is null && view.Row?.OnServer != true)
        {
            var tail = await home.Cli.LogsTailAsync(app.Container, OutputLines, ct);
            log = LogText.OfContainer((tail.StdOut + "\n" + tail.StdErr).Split('\n'));
        }
        if (await FactsAsync(app.Key, log, ended, down, ct) is not { } facts) return null;
        if (app.Running && !down && app.Engine is null && view.Row?.OnServer != true)
            facts = facts with { Written = await volumes.WrittenAsync(app.Container, ct) };
        var ignored = await IgnoredAsync(ct);
        var found = DiagnosisRules.Find(facts).Where(f => f.Level == FindingLevel.Problem || !ignored.Contains(Mark(app.Key, f.Id))).ToList();
        return new AppFindings(app.Key, null, down ? "Read from its container's output" : "Read from its settings and its files", found, facts.CanChange ? null : NotHere(facts));
    }

    private async Task<AppFindings?> ReadAsync(string key, Deployment dep, int? later, CancellationToken ct)
    {
        var log = LogText.OfDeploy(DeployPaths.ReadTail(DeployPaths.LogFile(options, dep.Id), LogLines));
        if (await FactsAsync(key, log, dep.Error, failed: true, ct) is not { } facts) return null;
        var found = DiagnosisRules.Find(facts with { Past = later is not null });
        var source = $"Read from deploy #{dep.Id.ToString(CultureInfo.InvariantCulture)}'s log";
        if (later is int next)
            return new AppFindings(key, dep.Id, source, [.. found.Where(f => f.Level == FindingLevel.Problem).Select(f => f with { Fix = null })],
                $"Deploy #{next.ToString(CultureInfo.InvariantCulture)} came after this one, so this is how it was then.");
        return new AppFindings(key, dep.Id, source, found, facts.CanChange ? null : NotHere(facts));
    }

    private static string? NotHere(DiagnosisFacts f) =>
        f.Preview ? "It's a preview: its settings are its app's, so they're changed there." : "Its services are set in its Compose file, so they're changed there.";

    private async Task<DiagnosisFacts?> FactsAsync(string key, LogText log, string? error, bool failed, CancellationToken ct)
    {
        if (await settings.LoadAsync(key, ct) is not { } view) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = view.App.AppId is int id ? await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct) : null;
        var made = row is null ? [] : await db.ManagedDatabases.AsNoTracking().Where(d => d.AppId == row.Id).Select(d => new { d.Kind, d.Variable }).ToListAsync(ct);
        return new DiagnosisFacts
        {
            Name = view.App.Title,
            Key = view.App.Key,
            Log = log,
            Error = error,
            Failed = failed,
            Preview = row?.IsPreview == true,
            CanChange = row is not { IsPreview: true } and not { IsCompose: true } && view.Access.Compose is null,
            Deploys = view.Git is not null,
            Builds = row?.Source is AppSource.Git or AppSource.Upload,
            Uploaded = row?.Source is AppSource.Upload,
            OnServer = row?.OnServer == true,
            Kind = Enum.TryParse<ProjectKind>(row?.DetectedKind, out var kind) ? kind : ProjectKind.Unknown,
            Settings = view.Container,
            BuildSettings = view.Git?.Build ?? new BuildSettings(),
            Builder = row is null ? ImageBuilder.Gitberth : BuilderOf(row),
            WebPort = view.Options.WebPort,
            HealthPath = view.Options.HealthCheckPath,
            Domain = row is null ? null : await domains.MainHostnameAsync(row.Id, ct),
            ReleaseCommand = row?.ReleaseCommand,
            VolumePrefix = view.Git is not null && row is not null ? $"gb-{row.Slug}-" : "",
            Databases = made.Select(d => (d.Kind, d.Variable)).ToList(),
        };
    }

    private static ImageBuilder BuilderOf(AppDefinition app) =>
        app.IsCompose || app.DockerfileMode == DockerfileMode.Custom ? ImageBuilder.Dockerfile
        : app.DockerfileMode == DockerfileMode.Railpack ? ImageBuilder.Railpack
        : app.DetectedKind switch { nameof(ProjectKind.Dockerfile) => ImageBuilder.Dockerfile, nameof(ProjectKind.Railpack) => ImageBuilder.Railpack, _ => ImageBuilder.Gitberth };

    // ---- Fixing it ----

    /// <summary>
    /// Fixes the findings asked for, all at once: they're looked up again first, so nothing is done for one that's gone, and
    /// what's done is what this service says, never what a page sent. The settings are saved, then the app is deployed once.
    /// </summary>
    /// <param name="deploymentId">The deploy they were read from; null when they're about the app as it is.</param>
    /// <param name="ids">The findings' <see cref="Finding.Id"/>s.</param>
    /// <param name="answers">What the person typed, by variable, for the fixes that ask.</param>
    public async Task<FixOutcome> FixAsync(string key, int? deploymentId, IReadOnlyCollection<string> ids, IReadOnlyDictionary<string, string>? answers = null, CancellationToken ct = default)
    {
        var found = deploymentId is int dep ? await OfDeployAsync(dep, ct) : await OfAppAsync(key, ct);
        if (found is null) return new FixOutcome(false, $"There's nothing to fix for {key}.");
        var chosen = found.Findings.Where(f => ids.Contains(f.Id) && f.Fix is not null).ToList();
        if (chosen.Count == 0) return new FixOutcome(false, found.Note ?? "That isn't wrong any more, or Gitberth can't fix it: look again.");
        var steps = chosen.SelectMany(f => f.Fix!.Steps).Distinct().ToList();
        // Deploying it again as it is changes nothing about it.
        Rights.Demand(steps.Count > 0 ? Act.ChangeApps : Act.Operate);
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ask in steps.OfType<FixStep.Ask>())
        {
            if (answers?.GetValueOrDefault(ask.Key)?.Trim() is not { Length: > 0 } value) return new FixOutcome(false, $"Type a value for {ask.Key} first.");
            given[ask.Key] = value;
        }
        if (await settings.LoadAsync(found.Key, ct) is not { } view) return new FixOutcome(false, $"There's no app called {found.Key}.");
        var appId = view.App.AppId;

        // A database first: when it can't be made, nothing else has changed.
        foreach (var step in steps.OfType<FixStep.Database>())
        {
            var made = await databases.AddAsync(found.Key, new DatabaseRequest(step.Kind, step.Key, Later: true), ct);
            if (!made.Ok) return new FixOutcome(false, made.Message);
            appId ??= made.AppId;
            // Any other app was recreated with it: what follows is about its new container.
            if (made.Job is { } recreated && await recreated.Completion is { Ok: false } failed) return new FixOutcome(false, failed.Message);
        }
        if (steps.OfType<FixStep.Release>().FirstOrDefault() is { } command)
        {
            var saved = await release.SaveAsync(found.Key, command.Command, null, null, ct);
            if (!saved.Ok) return new FixOutcome(false, saved.Message);
        }
        if (steps.OfType<FixStep.OwnVolume>().Select(o => o.Target).ToList() is { Count: > 0 } owned) await OwnAsync(view, owned, ct);

        view = await settings.LoadAsync(found.Key, ct) ?? view;
        var edit = await EditAsync(view, steps, given, ct);
        var plan = await settings.PlanAsync(found.Key, edit, ct);
        SettingsOutcome? applied = null;
        if (plan.Lines.Count > 0 || plan.Problems.Count > 0 || plan.Blocked is not null)
        {
            if (!plan.CanApply) return new FixOutcome(false, plan.Problems.FirstOrDefault()?.Message ?? plan.Blocked ?? plan.Consequence ?? "Gitberth can't change that here.");
            applied = await settings.ApplyAsync(plan, view.Git is null ? ApplyTiming.Now : ApplyTiming.NextDeploy, ct);
            if (!applied.Ok) return new FixOutcome(false, applied.Message);
        }
        if (await PortsAsync(view, appId, steps, ct) is { } refused) return new FixOutcome(false, refused);

        var what = Join(chosen.Select(f => Lower(f.Title)));
        logger.LogInformation("Fixing {App}: {What}", found.Key, what);
        if (view.Git is not null && appId is int deployed)
            return new FixOutcome(true, $"Fixed: {what}. {view.App.Title} is being deployed again.", await actions.DeployAsync(deployed, ct: ct), deployed);
        if (applied?.Job is { } job && await job.Completion is { Ok: false } bad) return new FixOutcome(false, bad.Message);
        // One that wasn't running is made again stopped, as any change leaves it: running is what the fix is for.
        if (!view.App.Running && await actions.StartAsync(found.Key, ct) is { } still) return new FixOutcome(false, $"{view.App.Title} has it now, but it doesn't start: {still}");
        return new FixOutcome(true, $"Fixed: {what}. {view.App.Title} was started again with it.");
    }

    // Every step that's a setting, as one change of them all.
    private async Task<SettingsEdit> EditAsync(SettingsView view, IReadOnlyList<FixStep> steps, IReadOnlyDictionary<string, string> given, CancellationToken ct)
    {
        var (container, choices, git) = (view.Container, view.Options, view.Git);
        var env = container.Env.ToList();
        var mounts = container.Mounts.ToList();
        IReadOnlySet<string>? there = null;

        void Set(string key, string value, bool secret, bool build)
        {
            // Every deploy's or production's own; a preview's stays as it is.
            var at = env.FindLastIndex(e => e.Key == key && e.Scope is EnvScope.All or EnvScope.Production);
            if (at < 0 || env[at].FromImage) env.Add(new EnvSetting(key, value, Secret: secret, BuildTime: build));
            else env[at] = env[at] with { Value = value, Secret = secret || env[at].Secret, BuildTime = build || env[at].BuildTime };
        }

        foreach (var step in steps)
            switch (step)
            {
                case FixStep.Volume v:
                    var name = v.Name;
                    if (git is null)
                    {
                        // A container's volumes are Docker's own names: one nobody has yet, called after the container.
                        there ??= await home.Cli.VolumeNamesAsync(ct) ?? new HashSet<string>();
                        var free = name = $"{view.App.Container}-{v.Name}";
                        for (var n = 2; there.Contains(name); n++) name = $"{free}-{n.ToString(CultureInfo.InvariantCulture)}";
                        await volumes.HandOverAsync(container.Image, container.User, [new VolumeAt(name, v.Target)], everything: false, ct);
                    }
                    mounts.Add(new MountSetting(MountKind.Volume, name, v.Target));
                    break;
                case FixStep.Writable w:
                    for (var i = 0; i < mounts.Count; i++)
                        if (mounts[i].Target == w.Target) mounts[i] = mounts[i] with { ReadOnly = false };
                    break;
                case FixStep.Variable v: Set(v.Key, v.Value, secret: false, v.BuildTime); break;
                case FixStep.Secret s: Set(s.Key, NewSecret(s.Shape), secret: true, s.BuildTime); break;
                case FixStep.Ask a: Set(a.Key, given[a.Key], a.Hidden, a.BuildTime); break;
                case FixStep.ToBuild b:
                    for (var i = 0; i < env.Count; i++)
                        if (env[i].Key == b.Key) env[i] = env[i] with { BuildTime = b.On };
                    break;
                case FixStep.WritableRoot: container = container with { ReadOnlyRootfs = false }; break;
                case FixStep.Memory m: container = container with { Resources = container.Resources with { MemoryBytes = m.Bytes } }; break;
                case FixStep.HealthPath h: choices = choices with { HealthCheckPath = h.Path }; break;
                case FixStep.Install i when git is not null: git = git with { Build = (git.Build ?? new BuildSettings()) with { InstallCommand = i.Command } }; break;
                case FixStep.Node n when git is not null: git = git with { Build = (git.Build ?? new BuildSettings()) with { NodeVersion = n.Major } }; break;
            }
        // The names marked secret go with an app's options when its container can't say which are.
        var secret = env.Where(e => e.Secret && !e.FromImage).Select(e => e.Key).Except(choices.SecretKeys, StringComparer.Ordinal).ToList();
        if (git is null && choices.SecretKeys.Count > 0 && secret.Count > 0) choices = choices with { SecretKeys = [.. choices.SecretKeys, .. secret] };
        return new SettingsEdit(view.ContainerId, view.Container, container with { Env = env, Mounts = mounts }, view.Options, choices, view.Git, git);
    }

    // Its ports, as the Network tab saves them: another web port, or a free host port. Returns why it couldn't.
    private async Task<string?> PortsAsync(SettingsView view, int? appId, IReadOnlyList<FixStep> steps, CancellationToken ct)
    {
        if (!steps.Any(s => s is FixStep.WebPort or FixStep.OtherHostPort)) return null;
        if (appId is not int id) id = (await catalog.AdoptAsync(view.App.Container, ct)).Id;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.Apps.AsNoTracking().Include(a => a.Ports).FirstOrDefaultAsync(a => a.Id == id, ct);
        var rows = (row?.Ports ?? []).OrderBy(p => p.Id).Select(PortRow.From).ToList();
        var loaded = AppSettingsModel.PortsKey(rows);
        foreach (var step in steps)
            if (step is FixStep.WebPort web && rows.FirstOrDefault(r => r.IsWeb) is { } main) main.ContainerPort = web.ContainerPort;
            else if (step is FixStep.OtherHostPort taken)
                foreach (var r in rows.Where(r => r.HostPort == taken.HostPort))
                    r.HostPort = await apps.SuggestHostPortAsync(taken.HostPort + 1, r.Protocol, id, rows.Select(o => o.HostPort ?? 0), ct);
        var saved = await actions.ApplyPortsAsync(id, rows, loaded, applyNow: view.Git is null, ct);
        return saved.Ok ? null : saved.Problems[0].Message;
    }

    // The volumes at these folders, files and all, to the user the app's image runs as: at once, as its deploy only looks at new ones.
    private async Task OwnAsync(SettingsView view, IReadOnlyList<string> targets, CancellationToken ct)
    {
        var chosen = view.Container.Mounts.Where(m => m.Kind == MountKind.Volume && targets.Contains(m.Target)).Select(m => new VolumeAt(m.Source, m.Target)).ToList();
        // The image whose program couldn't write: the newest build's, which may not be the one that runs.
        var image = view.Container.Image;
        if (view.App.AppId is int id && view.Git is not null)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var built = await db.Deployments.AsNoTracking().Where(d => d.AppId == id && d.ImageTag != null).OrderByDescending(d => d.Id).Select(d => d.ImageTag).FirstOrDefaultAsync(ct);
            if (built is not null && await home.Cli.ImageExistsAsync(built, ct)) image = built;
        }
        await volumes.HandOverAsync(image, view.Container.User, chosen, everything: true, ct);
    }

    internal static string NewSecret(SecretShape shape) => shape switch
    {
        SecretShape.LongHex => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(64)),
        SecretShape.Laravel => "base64:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        _ => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
    };

    private static string Join(IEnumerable<string> words) => DiagnosisRules.Join([.. words]);

    // A finding's title inside a sentence: "it can't write to /data", but "NEXT_PUBLIC_URL isn't its real address".
    private static string Lower(string title) => title.Length > 1 && char.IsLower(title[1]) ? char.ToLowerInvariant(title[0]) + title[1..] : title;

    // ---- Advice that's been put away ----

    /// <summary>Doesn't show this advice about the app again. A problem can't be put away: it goes when it's fixed.</summary>
    public async Task IgnoreAsync(string key, string id, CancellationToken ct = default)
    {
        Rights.Demand(Act.ChangeApps);
        var ignored = await IgnoredAsync(ct);
        if (ignored.Add(Mark(key, id))) await store.SetAsync(SettingKeys.IgnoredAdvice, JsonSerializer.Serialize(ignored.Order(StringComparer.Ordinal)), ct);
    }

    private static string Mark(string key, string id) => $"{key} {id}";

    private async Task<HashSet<string>> IgnoredAsync(CancellationToken ct)
    {
        if (await store.GetAsync(SettingKeys.IgnoredAdvice, ct) is not { Length: > 0 } json) return new(StringComparer.Ordinal);
        try
        {
            return new(JsonSerializer.Deserialize<string[]>(json) ?? [], StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }
}
