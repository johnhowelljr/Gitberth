using System.Globalization;
using System.Net.Sockets;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Sites;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <param name="Build">True: clone and build a new image. False: recreate the container from <paramref name="Image"/> (or the current image).</param>
/// <param name="GitRef">
/// Build this ref rather than the app's branch: a preview promoted to production builds its refs/pull/12/head. The app's own
/// branch (refs/heads/&lt;branch&gt;) with <paramref name="Commit"/> is one commit of that branch, asked for by name.
/// </param>
/// <param name="Commit">
/// Build exactly this commit of <paramref name="GitRef"/>, not its tip: the one the promoted preview ran, or one of the app's
/// own branch, which is built only when it's on the branch or production ran it before.
/// </param>
/// <param name="NoCache">Build without the build cache: every step runs again, and the base images are pulled.</param>
/// <param name="FromDeployment">A Compose app's deploy without a build: the deploy whose release (its files and images) it runs again.</param>
/// <param name="Moving">
/// A move to a server's deploy (<see cref="ServerMove"/>): the app as it is to run there (its server, and an image app's
/// settings read from its container here), never saved by the deploy; the move switches its row once this worked.
/// </param>
/// <param name="MovingValues">
/// A move from a server to this host's deploy: what it sets from the databases the move made here for it (its rows say the
/// server's until the switch).
/// </param>
/// <param name="WaitForChecks">
/// Wait for the commit's checks before going live, as the app's Wait for checks says, though a person started it (a manual
/// deploy goes live at once unless asked).
/// </param>
/// <param name="Resume">
/// Gitberth stopped during this deploy's rolling release: it goes on where the release was (its new version still runs next
/// to the old one), without a build or a release command. Queued again by the start-up (<see cref="Services.StartupTasks"/>).
/// </param>
public sealed record DeployRequest(int AppId, int DeploymentId, bool Build, string? Image = null, string? GitRef = null, string? Commit = null,
    bool NoCache = false, int? FromDeployment = null, AppDefinition? Moving = null, IReadOnlyList<Databases.ProvidedVariable>? MovingValues = null,
    bool WaitForChecks = false, bool Resume = false);

public sealed class DeployException(string message) : Exception(message);

/// <summary>A new commit the build filters, or its message, leave alone: the deploy ends Skipped and the running version stays.</summary>
internal sealed class DeploySkippedException(SkipVerdict verdict) : Exception(verdict.Reason)
{
    public SkipVerdict Verdict { get; } = verdict;
}

/// <summary>Whether a deploy can keep the app's domains' visitors on a running version throughout (<see cref="DeployPipeline.CanBridgeAsync"/>).</summary>
/// <param name="Ok">The new version starts next to the running one, so domain visitors aren't affected.</param>
/// <param name="Why">Why not, when the app has a domain that will notice; null when it can, or when no domain would notice.</param>
public sealed record BridgeCheck(bool Ok, string? Why)
{
    /// <summary>No domain would notice: domains are off, the app has none, or it isn't running.</summary>
    public static readonly BridgeCheck Unseen = new(false, null);
}

/// <summary>
/// One deploy: clone → detect → build → swap → verify. A failed build never touches the running container,
/// and a new container that doesn't stay up is replaced by the previous one again.
/// </summary>
/// <param name="hostPorts">Picks the spare port a new version starts on next to the old one; without it (in tests) no host port counts as taken.</param>
/// <param name="hostScanner">Says whether the host has an IPv6 address the internet can reach; without it (in tests) it has none.</param>
/// <param name="downStates">Puts the app's domains on the down page while a swap has to stop the running container; without it (in tests) they stay as they are.</param>
/// <param name="databases">
/// The app's databases (Settings › Databases), whose connection strings each deploy sets, and a preview's own, made before
/// its first build; without it (in older tests) nothing is set from them.
/// </param>
/// <param name="engines">
/// The engines: every build, and every deploy of an app of this host's, runs on the home engine's docker; an app on a
/// server is deployed through its server's engine (<paramref name="servers"/>).
/// </param>
/// <param name="composer">Runs docker compose for Compose apps; without it (in older tests) one is made over the home engine.</param>
/// <param name="builtIns">Where an app installed from a template is reached (APP_URL…), set at each of its deploys; without it (in tests) nothing is.</param>
/// <param name="gitLab">GitLab's API, which a GitLab app's build filters ask what a push changed (its compare); without it git compares the commits.</param>
/// <param name="railpack">Plans a Railpack build (railpack prepare); without it (in older tests) there's no Railpack, as in an image without it.</param>
/// <param name="buildKit">gitberth-buildkit, where Railpack builds run; without it (in tests) one is made over the home engine.</param>
/// <param name="uploads">An uploaded app's kept uploads, which its deploys unpack; without it (in tests) one is made over <paramref name="options"/>.</param>
/// <param name="commands">Runs an app's release command before a new version takes over; without it (in tests) one is made over the home engine.</param>
/// <param name="sharedVariables">[B6] Settings › Shared variables, which each deploy sets beside the app's own; without it (in older tests) none.</param>
/// <param name="containers">
/// Every container as last listed, shared with the loops, where <see cref="TidyBridgesAsync"/> looks for a deploy's leftovers
/// every watcher pass at no cost while nothing changes; without it (in tests) the docker CLI lists them each time.
/// </param>
/// <param name="servers">The apps on servers: their engines, identities and swaps; without it no app is deployed to a server.</param>
/// <param name="agentFiles">Where Gitberth's agent is, which a server's image gets; without it, the one in Gitberth's own image.</param>
/// <param name="registries">The sign-ins of Settings › Registries, which an image app on a server is pulled with; without it (in tests) it's pulled without one.</param>
/// <param name="imageService">
/// Asks a registry for a base image's digest when a build that resolves its bases there (Railpack's) didn't say which it
/// used; without it (in tests) such a base has no digest, and isn't watched.
/// </param>
/// <param name="checksWaiter">
/// Wait for checks before going live: reads a built deploy's commit's checks until the app's gate lets it go live; without it
/// (in tests) no deploy waits.
/// </param>
public sealed partial class DeployPipeline(
    IDbContextFactory<GitberthDb> dbFactory,
    GitClient git,
    Engines.IEngines engines,
    ProjectAnalyzer analyzer,
    AppLocks locks,
    LiveLogHub hub,
    SecretProtector protector,
    GitberthOptions options,
    IHttpClientFactory httpFactory,
    RepoVariables repoVariables,
    DomainService domains,
    WatchState watch,
    IHostApplicationLifetime lifetime,
    ILogger<DeployPipeline> logger,
    HostPortMap? hostPorts = null,
    HostScanner? hostScanner = null,
    IDeployReporter? reporter = null,
    DownStates? downStates = null,
    Audit.AuditLog? audit = null,
    Databases.DatabaseService? databases = null,
    Compose.ComposeRunner? composer = null,
    Templates.TemplateBuiltIns? builtIns = null,
    GitLabApi? gitLab = null,
    Railpack.IRailpackPlanner? railpack = null,
    Railpack.RailpackBuildKit? buildKit = null,
    Sources.UploadStore? uploads = null,
    ReleaseCommands? commands = null,
    Workbench.ConfigFiles? configFiles = null,
    SharedVariables.SharedStore? sharedVariables = null,
    ContainerSnapshot? containers = null,
    ServerApps? servers = null,
    IAgentFiles? agentFiles = null,
    Images.RegistryService? registries = null,
    RewriteTargets? rewrites = null,
    IgnoredBuildStep? ignoreStep = null,
    Images.ImageService? imageService = null,
    ImageResizing.ImageResizer? imageResizer = null,
    ChecksWaiter? checksWaiter = null,
    Analytics.AnalyticsStore? analytics = null,
    Security.UserAccounts? users = null,
    VolumeKeeper? volumeKeeper = null)
{
    // The ignored build step's runner (Vercel's Ignored Build Step); tests that don't give one get the home engine's.
    private IgnoredBuildStep IgnoreStep => ignoreStep ?? (_ownIgnoreStep ??= new IgnoredBuildStep(engines.Home,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<IgnoredBuildStep>.Instance));
    private IgnoredBuildStep? _ownIgnoreStep;

    /// <summary>
    /// A static site's Dockerfile (Gitberth's own) with its upstreams' checked addresses built in (NginxRouting.WithProxies),
    /// each other site with none said in the deploy's log; as it was without upstreams, or without the look-ups.
    /// </summary>
    internal async Task<string> PinnedAsync(string dockerfile, DeployLog log, CancellationToken ct)
    {
        if (NginxRouting.ProxiesIn(dockerfile) is not { Count: > 0 } targets) return dockerfile;
        var hosts = targets.Select(t => t.Host).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        log.Step($"Rewrites to {string.Join(", ", hosts)} go only to the public addresses Gitberth finds for them: the ones it finds now are built in, and on this host it looks again as the site starts and every 5 minutes");
        if (rewrites is null) return dockerfile;
        var addresses = await rewrites.AddressesAsync(hosts, ct);
        foreach (var host in hosts.Where(h => addresses.GetValueOrDefault(h) is not { Count: > 0 }))
            log.Line($"warning: rewrites to {host} aren't proxied: Gitberth finds no public address for it, and the site reaches no other.");
        return NginxRouting.WithProxies(dockerfile, addresses);
    }

    // How long a report may hold a deploy up: GitHub being slow never delays the next deploy for long.
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(10);

    private const string Restarted = "Gitberth restarted during this deploy. It's tried again automatically.";

    private const int KeepImages = 3;

    // This host's docker: every build runs there, and so does every deploy of an app of this host's (an app on a server
    // takes ServerDeployAsync, through its server's engine).
    private readonly IDockerCli _docker = engines.Home.Cli;
    internal TimeSpan HealthTimeout { get; set; } = TimeSpan.FromSeconds(60); // How long a health check may take; shorter in tests.
    private readonly SemaphoreSlim _buildGate = new(1, 1);
    // Held from choosing a spare port until a container publishes it, so two deploys never pick the same one.
    private readonly SemaphoreSlim _spareGate = new(1, 1);

    /// <summary>What a build's log says where builds can't reach the other containers by name (see <see cref="Engines.EngineBuilds.ReachesContainers"/>).</summary>
    internal const string NoReachLine = "This engine has no BuildKit of its own, so the build runs in a BuildKit container and can't reach the other containers by name.";

    /// <summary>
    /// On an engine without BuildKit of its own, buildx's builder joins Gitberth's network before a build, so the build's RUN
    /// steps reach the containers there by name (<see cref="Engines.EngineBuilds.JoinBuilderAsync"/>). Whether it's there;
    /// when it can't join, the log says why.
    /// </summary>
    private async Task<bool> JoinBuilderAsync(DeployLog log, CancellationToken ct)
    {
        if (await Engines.EngineBuilds.JoinBuilderAsync(_docker, options.Network, ct) is not { } why) return true;
        log.Line($"buildx's builder ({Engines.EngineBuilds.BuildxBuilder}) couldn't join the {options.Network} network ({why}).");
        return false;
    }

    /// <summary>
    /// A build, and on an engine without BuildKit of its own, again for each base image it couldn't find in a registry that
    /// this host has (built, loaded or tagged here: <see cref="LocalCopyAsync"/>): buildx's builder can't see the engine's
    /// images, so each is handed to the build from this host's copy, as an OCI layout in <paramref name="dir"/>
    /// (<see cref="Engines.OciLayout"/>), by a named build context added to <paramref name="contexts"/>, which
    /// <paramref name="build"/> passes on. The layouts stay for the build step's own tries after this one, whose arguments
    /// still name them: the caller removes <paramref name="dir"/> once its build step is over.
    /// </summary>
    internal async Task<ProcessResult> WithLocalBasesAsync(Engines.EngineCan can, string dir, List<string> contexts, Func<Task<ProcessResult>> build,
        DeployLog log, CancellationToken ct)
    {
        var result = await build();
        if (result.Ok || can.HasFlag(Engines.EngineCan.OwnBuildKit)) return result;
        // One base at a time, as the build names them: a Dockerfile of several stages can start from several.
        for (var n = 0; n < MaxLocalBases && !result.Ok; n++)
        {
            if (Engines.EngineBuilds.MissingBase(result.StdOut + result.StdErr) is not { } missing
                || Engines.EngineBuilds.BaseContextName(missing) is not { } name
                || contexts.Any(c => c.StartsWith(name + "=", StringComparison.Ordinal))
                || await LocalCopyAsync(missing, ct) is not { } local) break;
            log.Step($"{name} is only on this host, where buildx's builder can't see it, so the build gets this host's copy…");
            string layout;
            try
            {
                layout = await Engines.OciLayout.SaveAsync(_docker, local, Path.Combine(dir, n.ToString(System.Globalization.CultureInfo.InvariantCulture)), ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException
                or System.Text.Json.JsonException)
            {
                log.Line($"{name} couldn't be handed to the build: {ex.Message.TrimEnd('.')}.");
                break;
            }
            // Under the name the Dockerfile gives it, whichever name this host has it by.
            contexts.AddRange(Engines.EngineBuilds.BaseContext(name, layout));
            result = await build();
        }
        return result;
    }

    /// <summary>
    /// This host's copy of a base image a build couldn't find in any registry: by the name the build asked for
    /// (docker.io/m5b/base:1, as Docker's CLI names what it builds, pulls and tags, on Podman too), else by Podman's own name
    /// for a short one (localhost/m5b/base:1: podman build's and podman tag's, and docker load's of an archive that names it
    /// so). Null when this host has neither.
    /// </summary>
    private async Task<string?> LocalCopyAsync(string reference, CancellationToken ct)
    {
        if (await _docker.ImageExistsAsync(reference, ct)) return reference;
        return Engines.EngineBuilds.PodmansLocalName(reference) is { } local && await _docker.ImageExistsAsync(local, ct) ? local : null;
    }

    /// <summary>Removes the layouts <see cref="WithLocalBasesAsync"/> handed a build step, once the step is over.</summary>
    private static void DropLocalBases(string dir) => DeployPaths.TryDeleteDirectory(dir);

    /// <summary>The most base images only this host has that one build is handed.</summary>
    private const int MaxLocalBases = 8;

    // What the engine builds run on can do, which decides how a build's image lands in it (Engines.EngineBuilds).
    private Task<Engines.EngineCan> BuildsCanAsync(CancellationToken ct) => engines.Home.ReadCanAsync(ct);

    /// <summary>
    /// The name endings of the container a new version starts in next to the old one (see <see cref="SwapWithBridgeAsync"/>),
    /// and of the old container while a swap moves it aside. A slug never contains '_', so no app's own container can be
    /// named like these.
    /// </summary>
    public const string BridgeSuffix = "_next";
    public const string PreviousSuffix = "_prev";

    // A variable is secret when it's marked so, or when its name or value looks it.
    private static bool Secret(EnvVar v, string value) => v.IsSecret || LooksSecret(v.Key, value);

    // A RAILPACK_ value is looked at without its $NAME references (RailpackSettings): one that names a secret holds none,
    // and goes to Railpack as it is.
    private static bool LooksSecret(string key, string value, IReadOnlyCollection<string>? secretKeys = null) => EnvRules.IsRailpackKey(key)
        ? secretKeys?.Contains(key) == true || Railpack.RailpackSettings.LooksSecret(key, value)
        : Masking.IsSecret(key, value, secretKeys);

    /// <summary>
    /// Holds builds off while the build cache is cleared (<see cref="BuildCache"/>) or the disk cleaned up, or null when a
    /// build (or another holder) has the gate now. A deploy that gets to its build meanwhile waits for it, as it waits for
    /// another build, and its log says what for: "Waiting for " and <paramref name="why"/> ("the disk cleanup to finish"),
    /// or for another build when there's none. <paramref name="holder"/> is what another holder that's refused meanwhile
    /// is told ("The disk cleanup is running"): see <see cref="Holder"/>.
    /// </summary>
    public IDisposable? TryHoldBuilds(string? why = null, string? holder = null)
    {
        if (!_buildGate.Wait(0)) return null;
        (_holdWhy, _holder) = (why, holder);
        return new GateHold(this);
    }

    // What holds builds off now, when it isn't a build: the wait line says it, and a refused holder is told who has it.
    private volatile string? _holdWhy;
    private volatile string? _holder;

    /// <summary>What a deploy's log says while it waits for the build gate.</summary>
    internal string WaitLine => $"Waiting for {_holdWhy ?? "another build to finish"}…";

    /// <summary>
    /// What holds builds off now, as the start of a sentence ("The disk cleanup is running"); null while a build has the
    /// gate, or nothing does.
    /// </summary>
    public string? Holder => _holder;

    private sealed class GateHold(DeployPipeline pipeline) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            (pipeline._holdWhy, pipeline._holder) = (null, null);
            pipeline._buildGate.Release();
        }
    }

    /// <summary>How long a new container has to stay up before it counts as working.</summary>
    internal TimeSpan StableFor { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>How often a new container's state is read while it's checked.</summary>
    internal TimeSpan StatePoll { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>How long to wait for cloudflared to say it runs a changed route.</summary>
    internal TimeSpan TunnelWait { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>How long a container may take to open the app's port before visitors are sent to it; zero to not wait.</summary>
    internal TimeSpan ListenWait { get; set; } = TimeSpan.FromSeconds(60);

    public async Task RunAsync(DeployRequest request, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var dep = await db.Deployments.FirstOrDefaultAsync(d => d.Id == request.DeploymentId, CancellationToken.None);
        // A move's: the app as it runs there, which this deploy never saves (the move switches its row once it worked).
        var app = request.Moving is { } moving && moving.Id == request.AppId ? moving
            : await db.Apps.Include(a => a.Ports).Include(a => a.EnvVars).Include(a => a.Volumes).AsSplitQuery()
                .FirstOrDefaultAsync(a => a.Id == request.AppId, CancellationToken.None);
        var moves = request.Moving is not null;
        if (dep is null || app is null || dep.Status != DeployStatus.Queued)
        {
            hub.Close(request.DeploymentId);
            return;
        }
        // Only a Git app has something to build and a container a deploy makes; any other app's container is the change
        // engine's. AppActions never queues one, so this only guards against a row that changed source meanwhile.
        if (!app.Deployed)
        {
            dep.Status = DeployStatus.Failed;
            dep.Error = $"{app.Name} isn't a Git app, so it isn't deployed.";
            dep.FinishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            hub.Close(request.DeploymentId);
            Audited(app, dep, null);
            return;
        }
        // From here it runs, as the one who asked for it (the queue runs it as them), and its outcome is recorded too.
        if (!request.Resume) Started(app, dep, noCache: request.Build && (request.NoCache || dep.NoCache));

        // What ran before, for the audit log's "commit: before → after".
        var previousCommit = app.CurrentCommit;
        // The image it ran: a deploy without a build that runs another one (a rollback) takes that image's base images.
        var previousImage = app.CurrentImage;
        // A preview is deployed with its parent's settings, copied again now, and its parent's variables for previews.
        PreviewInfo? preview = null;
        AppDefinition? parent = null;
        if (app.ParentAppId is int parentId)
        {
            preview = await db.Previews.FirstOrDefaultAsync(p => p.AppId == app.Id, CancellationToken.None);
            parent = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.EnvVars).Include(a => a.Volumes).Include(a => a.Networks).AsSplitQuery()
                .FirstOrDefaultAsync(a => a.Id == parentId, CancellationToken.None);
            // A fork's code is never built or run again once its app stops previewing forks (its preview goes on the next look).
            var forkRefused = preview is { FromFork: true } && parent is { PreviewForks: false };
            // Its volumes as the copy leaves them never take a name another app has, nor a new one a volume Docker has.
            // Checked before they're saved, so a preview that isn't started never holds such a name either, and nothing
            // else's deploy stops for it.
            var volumeProblem = preview is null || parent is null || forkRefused ? null : await PreviewVolumesProblemAsync(db, app, parent);
            if (preview is null || parent is null || forkRefused || volumeProblem is not null)
            {
                dep.Status = DeployStatus.Failed;
                dep.Error = forkRefused ? $"{parent!.Name} doesn't preview pull requests from forks any more, so this one isn't deployed."
                    : volumeProblem ?? "The app this previews is gone, so the preview isn't deployed.";
                dep.FinishedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
                hub.Close(request.DeploymentId);
                Audited(app, dep, null);
                return;
            }
            await db.Entry(app).Collection(a => a.Networks).LoadAsync(CancellationToken.None);
            Previews.PreviewCopy.Sync(app, parent, preview);
            await db.SaveChangesAsync(CancellationToken.None);
            // An environment's database is its own choice (Add environment), not its parent's previews': read as the parent's
            // here only (the parent's row isn't tracked, so nothing of it is saved).
            if (preview.IsEnvironment) parent.PreviewDatabases = preview.Databases ?? PreviewDatabaseMode.Empty;
        }
        // Whose variables it takes: production's, a preview's, or one environment's (staging).
        var target = parent is null ? Apps.EnvTarget.Production : Apps.EnvTarget.Of(preview);
        var environment = target.Scope == EnvScope.Environment ? target.Environment : null;

        // An app on a server: its engine, or why it can't go there yet, before anything is built.
        var (server, refused) = await ServerRefusalAsync(db, app, parent);
        if (refused is not null)
        {
            dep.Status = DeployStatus.Failed;
            dep.Error = refused;
            dep.FinishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            hub.Close(request.DeploymentId);
            Audited(app, dep, null);
            return;
        }

        // Empty values mean "not set", so a suggested-but-unfilled variable never overrides the app's own default. Production
        // gets the app's values for every deploy and for production; a preview its parent's for every deploy and for previews.
        var env = Apps.EnvScopes.ForDeploy((parent ?? app).EnvVars, target)
            .Select(v => (Var: v, Value: protector.TryUnprotect(v.ProtectedValue)))
            .Where(x => x.Value.Length > 0)
            .ToList();
        // [B6] Shared variables (Settings › Shared variables) that reach the app, for this deploy's scope (a preview's are its
        // parent's): the app's own value of a name wins. From here they go wherever its own go (the container, the build when
        // build-time, a release command, a Compose app's file), secret as they're marked or look.
        var sharedTaken = sharedVariables is null ? SharedVariables.SharedForDeploy.None
            : await sharedVariables.ForDeployAsync((parent ?? app).Id, target, env.Select(x => x.Var.Key).ToHashSet(StringComparer.Ordinal), CancellationToken.None);
        // A preview of a pull request from a fork gets none of the app's secrets unless the app gives them (its Previews
        // settings): the fork's code reads whatever its preview gets. A secret's name isn't given at all, so no other source
        // (a shared or the repo's value of the same name) stands in for it. The repo's own secret ones go once they're read.
        var withheld = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var forkWithoutSecrets = Previews.PreviewCopy.WithoutSecrets(parent, preview);
        if (forkWithoutSecrets)
        {
            withheld.UnionWith(env.Where(x => Secret(x.Var, x.Value)).Select(x => x.Var.Key));
            withheld.UnionWith(sharedTaken.Values.Where(s => Secret(SharedVariables.SharedStore.AsEnvVar(s), s.Value)).Select(s => s.Key));
            env = env.Where(x => !withheld.Contains(x.Var.Key)).ToList();
            sharedTaken = sharedTaken with { Values = sharedTaken.Values.Where(s => !withheld.Contains(s.Key)).ToList() };
        }
        env.AddRange(sharedTaken.Values.Select(s => (Var: SharedVariables.SharedStore.AsEnvVar(s), Value: s.Value)));
        var sharedKeys = sharedTaken.Values.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        // The app's own values that look secret (a secret-sounding name, a URL with a password) are secret whatever their mark:
        // they never go on docker's argv or into the log.
        var own = env.Select(x => new EnvValue(x.Var.Key, x.Value, Secret(x.Var, x.Value))).ToList();
        // A build that's cut short by a restart is retried by the watcher; a recreate or rollback isn't.
        var restarted = request.Build ? Restarted : "Gitberth restarted during this deploy, so it didn't finish. Run it again.";

        var live = hub.Open(dep.Id);
        using var log = new DeployLog(DeployPaths.LogFile(options, dep.Id), live, own.Where(e => e.IsSecret).Select(e => e.Value));
        var workDir = Path.Combine(options.WorkDir, $"dep-{dep.Id}");
        // A rolling release that goes on after a restart keeps when the deploy started.
        if (!request.Resume || dep.StartedAt is null) dep.StartedAt = DateTime.UtcNow;
        if (dep.Trigger == DeployTrigger.BaseImage && !request.Resume) log.Step(Images.BaseImageWords.Deploying(dep.RebuiltFor, app.Name));
        // Without the cache only when it builds: a recreate has nothing to build.
        dep.NoCache = request.Resume ? dep.NoCache : request.Build && (request.NoCache || dep.NoCache);
        SkipVerdict? skipped = null;
        // Which of the app's databases this deploy set: one added or taken off while it ran is still to be made live.
        string? databasesStamp = null;
        // The image this deploy built is Railpack's: the audit log says so.
        var builtWithRailpack = false;
        // Its new container on its server passed its checks and runs as the app.
        var passedOnServer = false;
        try
        {
            // The repo's variables in GitHub come first; the app's own values in Gitberth win. Like on Vercel, the GitHub
            // ones are there at build time too: they're plain config the repo already shares. A GitLab project's CI/CD
            // variables take their place, for production or for previews by their environment scope.
            // An inline Compose app has no repo, so no GitHub variables either.
            var repo = app.FromRepo ? await repoVariables.ForDeployAsync(app.Owner, app.Repo, CancellationToken.None, preview: parent is not null, environment: environment)
                : new RepoVariablesResult([], null);
            // Where they're kept, as the log says it: "the repo's GitHub variables", a GitLab project's CI/CD variables, a
            // Forgejo or Gitea repo's Actions variables, a Bitbucket repo's repository variables.
            var (vars, varsHost) = RepoVariables.Words(app.Owner);
            if (app.FromRepo) await ForgetVariablesIfDeletedAsync(db, app);
            var usable = repo.Variables.Where(v => v.Value.Length > 0 && EnvRules.IsValidKey(v.Name)).ToList();
            // Marked secret in Gitberth, even when the value itself comes from the repo's host.
            var secretKeys = (parent ?? app).EnvVars.Where(v => v.IsSecret).Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Set by Gitberth from the app's databases (Settings › Databases): its own connection strings, or a preview's own,
            // made for it now before anything is built. They win over the Environment tab's values and GitHub's, and are
            // secret wherever they go, the build included.
            // A preview's copy of production's database is made from what production gets: for a GitLab project, its variables
            // for production; Gitberth reads that, the preview never gets it.
            var forProduction = repo.All is null ? usable : repo.ForProduction.Where(v => v.Value.Length > 0 && EnvRules.IsValidKey(v.Name)).ToList();
            // The repo's secret ones (masked there, or secret by their look or their mark here), for a fork's preview that
            // gets no secrets, and any of the same name as a secret already left out.
            if (forkWithoutSecrets)
            {
                withheld.UnionWith(usable.Where(v => withheld.Contains(v.Name) || v.Masked || LooksSecret(v.Name, v.Value, secretKeys)).Select(v => v.Name));
                usable = usable.Where(v => !withheld.Contains(v.Name)).ToList();
            }
            // On a server, its databases are containers of their own there: made (or started) first, so the variables below
            // point at where they answer.
            if (server is { } onServer && databases is not null && parent is null) await ServerDatabasesAsync(app, onServer.Deploys, dep.Id, workDir, log, ct);
            // A preview on a server: its own there, made the same way, empty (its parent's Previews settings), or none.
            var provided = databases is null ? []
                : server is { } previewOn && parent is not null ? await ServerPreviewDatabasesAsync(app, parent, previewOn.Deploys, dep.Id, workDir, log, ct, target)
                : request.MovingValues is { } given && parent is null ? given
                : await DatabaseValuesAsync(app, parent, forProduction, log, ct, target);
            var providedKeys = provided.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            databasesStamp = databases is null || parent is not null ? null : await databases.StampAsync(app.Id, CancellationToken.None);
            if (provided.Count > 0)
            {
                // The URL, and its password on its own: an app or a build that prints one part of it never shows it.
                log.Mask(provided.SelectMany(p => p.Secrets));
                // A template's app on a server keeps the values its file makes of its database's (DATABASE_URL:
                // ${DATABASE_URL}?sslmode=disable): each deploy fills them in with it (TemplateValuesAsync).
                var composed = TemplateComposed(app, own);
                var replaced = own.Where(e => providedKeys.Contains(e.Key) && !sharedKeys.Contains(e.Key) && !composed.Contains(e.Key)).Select(e => e.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var sharedReplaced = own.Where(e => providedKeys.Contains(e.Key) && sharedKeys.Contains(e.Key)).Select(e => e.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                own = own.Where(e => !providedKeys.Contains(e.Key) || composed.Contains(e.Key))
                    .Concat(provided.Where(p => !composed.Contains(p.Key)).Select(p => new EnvValue(p.Key, p.Value, IsSecret: p.Secret))).ToList();
                log.Step($"Set by Gitberth from {(parent is null ? "its" : environment is not null ? "the environment's own" : "the preview's own")} databases: {string.Join(", ", provided.Select(p => $"{p.Key} ({p.From})"))}");
                if (replaced.Count > 0)
                    log.Line($"In place of the value{(replaced.Count == 1 ? "" : "s")} set on the Environment tab: {string.Join(", ", replaced)}.");
                if (sharedReplaced.Count > 0)
                    log.Line($"In place of the shared variable{(sharedReplaced.Count == 1 ? "" : "s")}: {string.Join(", ", sharedReplaced)}.");
            }
            // [B6] What the shared variables gave, and which the app's own values took over.
            if (sharedTaken.Values.Where(s => !providedKeys.Contains(s.Key)).Select(s => s.Key).ToList() is { Count: > 0 } sharedUsed)
                log.Step($"Using {sharedUsed.Count} shared variable{(sharedUsed.Count == 1 ? "" : "s")} from Settings › Shared variables: {string.Join(", ", sharedUsed)}");
            if (sharedTaken.LeftToOwn.Count > 0)
                log.Line($"The app's own value wins over the shared one: {string.Join(", ", sharedTaken.LeftToOwn)}.");
            var ownKeys = own.Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (parent is not null && preview is not null)
            {
                log.Step(environment is not null
                    ? $"The {environment} environment of {parent.Name} ({preview.Branch}): its settings are {parent.Name}'s, and so are its variables for all deploys and for {environment}"
                    : $"A preview of {parent.Name} ({Previews.PreviewNames.Label(preview.Kind, preview.Branch, preview.PullRequest, RepoRef.HostOf(parent.Owner))}): its settings are {parent.Name}'s, and so are its variables for previews");
                var leftOut = Previews.PreviewCopy.LeftOut(parent.Volumes);
                if (leftOut.Count > 0)
                    log.Line($"Not mounted, because a preview never writes into production's folders: {string.Join(", ", leftOut.Select(v => $"{v.Source} at {v.Target}"))}.");
                // A fork's code never gets the app's secrets, unless the app gives them. A database of the preview's own, which
                // Gitberth made for it, still reaches it under that name: it's the preview's, not production's.
                if (Previews.PreviewCopy.SecretsLeftOut(withheld.Where(k => !providedKeys.Contains(k)).ToList()) is { } notGiven) log.Line(notGiven);
                // The host's devices, and for a fork what reaches the host, stay production's.
                foreach (var line in Previews.PreviewCopy.ExtrasLeftOut(Apps.GitExtras.Parse(parent.RuntimeExtras), preview.FromFork, parent.PreviewHostAccess)) log.Line(line);
                foreach (var (tmpfs, volume) in Previews.PreviewCopy.TmpfsUnderVolumes(Apps.GitExtras.Parse(parent.RuntimeExtras), app.Volumes))
                    log.Line($"No tmpfs at {tmpfs.Target}: the preview keeps its volume {VolumeNames.Resolve(app.Slug, volume.Source)} there, and Docker mounts one thing at a path.");
            }
            // A preview never gets production's database without being told to: stopped before anything is built, since a
            // build can run migrations. A database of its own that Gitberth made for it takes production's place.
            // [B6] A shared variable for every deploy that names a database reaches the preview with production's value too.
            if (parent is not null && preview is not null
                && Previews.PreviewDatabases.Find(parent.EnvVars.Where(v => !withheld.Contains(v.Key)).Select(v => (v.Key, protector.TryUnprotect(v.ProtectedValue), v.Scope, v.Environment))
                        .Concat(sharedTaken.Values.Select(s => (s.Key, s.Value, s.Scope, s.Environment))),
                    usable.Select(v => (v.Name, v.Value)), providedKeys, target) is { Count: > 0 } toPreview)
                throw new DeployException(Previews.PreviewDatabases.Refusal(toPreview, parent.Name, vars, environment));
            var overridden = usable.Where(v => ownKeys.Contains(v.Name)).Select(v => v.Name).ToList();
            var listener = usable.Where(v => !ownKeys.Contains(v.Name) && ListenerKeys.Contains(v.Name)).Select(v => v.Name).ToList();
            var fromGitHub = usable
                .Where(v => !ownKeys.Contains(v.Name) && !ListenerKeys.Contains(v.Name))
                // A GitLab variable masked there is secret here too.
                .Select(v => new EnvValue(v.Name, v.Value, v.Masked || LooksSecret(v.Name, v.Value, secretKeys)))
                .ToList();
            log.Mask(fromGitHub.Where(e => e.IsSecret).Select(e => e.Value));
            if (repo.Error is not null)
                log.Line(repo.Saved
                    ? $"warning: {vars} couldn't be read, so the copy kept from the last read is used. " + repo.Error
                    : $"warning: {vars} weren't used. " + repo.Error);
            foreach (var note in repo.Notes) log.Line(note);
            if (fromGitHub.Count > 0)
                log.Step(RepoRef.IsGitLab(app.Owner)
                    ? $"Using {fromGitHub.Count} variable{(fromGitHub.Count == 1 ? "" : "s")} from the project's GitLab CI/CD variables ({(parent is null ? "scopes * and production" : "scopes * and preview/*")})"
                    : $"Using {fromGitHub.Count} variable{(fromGitHub.Count == 1 ? "" : "s")} from the repo's {varsHost} settings");
            if (overridden.Count > 0) log.Line($"Set in Gitberth for this app, so the {varsHost} value isn't used: {string.Join(", ", overridden)}");
            if (listener.Count > 0) log.Line($"Not used from {varsHost}, because Gitberth sets where the app listens: {string.Join(", ", listener)}. Set it on the app in Gitberth to override.");
            var runtimeEnv = fromGitHub.Concat(own).ToList();
            // A database's connection string reaches the build too (frameworks migrate there), always as a secret.
            var buildEnv = fromGitHub
                .Concat(env.Where(x => x.Var.BuildTime && !providedKeys.Contains(x.Var.Key)).Select(x => new EnvValue(x.Var.Key, x.Value, Secret(x.Var, x.Value))))
                .Concat(provided.Select(p => new EnvValue(p.Key, p.Value, IsSecret: p.Secret)))
                .ToList();
            var gitHubKeys = fromGitHub.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
            // What Vercel's variables tell the app: its main domain, and whether its branch is the repo's production one. A
            // preview is a preview whatever its branch: its own domain, and its parent's as the production one.
            var vercelFor = !app.VercelVariables || !app.FromRepo ? null
                : preview is not null && parent is not null
                    ? new VercelContext(await domains.MainHostnameAsync(app.Id, CancellationToken.None), Production: false,
                        await domains.MainHostnameAsync(parent.Id, CancellationToken.None), preview.PullRequest, Preview: true, TargetEnv: environment)
                    : new VercelContext(await domains.MainHostnameAsync(app.Id, CancellationToken.None), await IsProductionBranchAsync(app),
                        Branch: request.GitRef is null || request.GitRef == OwnBranchRef(app) ? null : await PromotedBranchAsync(db, app.Id, request.GitRef));
            // What the build fetches: one commit of the app's own branch asked for by name (deploy_app's commit, checked to be on
            // the branch when it's fetched); the promoted preview's exact commit; the preview's ref; the branch's tip otherwise.
            // An uploaded app's: the upload asked for (its SHA-256), else its newest.
            var fetch = app.FromUpload ? new BuildSource(null, request.Commit, Promoted: false)
                : request.GitRef is { } gitRef && gitRef == OwnBranchRef(app) ? new BuildSource(null, request.Commit, Promoted: false)
                : request.GitRef is not null ? new BuildSource(request.GitRef, request.Commit, Promoted: true)
                // A preview's base image update builds the commit it runs (request.Commit); any other of its deploys its ref's newest.
                : preview is not null ? new BuildSource(preview.Ref, dep.Trigger == DeployTrigger.BaseImage ? request.Commit : null, Promoted: false, From: Previews.PreviewNames.HeadRepoOf(app.Owner, preview))
                : new BuildSource(null, null, Promoted: false);
            // An automatic deploy of a new commit may ask the ignored build step: with the variables the build would run with.
            if (BuildFilters.CanSkip(dep.Trigger)) fetch = fetch with { Asking = new SkipContext(runtimeEnv, vercelFor) };

            Prepared prepared;
            SwapOutcome outcome;
            if (app.IsCompose)
            {
                // A Compose app: its services from its Compose file, as one project, with the same variables.
                (prepared, outcome) = await ComposeAsync(db, app, dep, request, preview, runtimeEnv, buildEnv, gitHubKeys, vercelFor, fetch, provided, workDir, log, ct);
            }
            else
            {
                // Railpack's settings configure its build whatever their mark: a RAILPACK_ value saved before that rule still gets there.
                var railpackValues = runtimeEnv.Where(e => EnvRules.IsRailpackKey(e.Key)).ToList();
                // An image app on a server pulls its image where a Git app builds its own.
                prepared = request.Build && server is not null && !app.Built ? await PullAsync(app, dep, log, ct)
                    : request.Build ? await BuildAsync(db, app, dep, buildEnv, gitHubKeys, vercelFor, runtimeEnv.Select(e => e.Key).ToList(), railpackValues, fetch, workDir, log, ct)
                    : await PrepareImageAsync(app, request, dep, log);
                builtWithRailpack = request.Build && prepared.Railpack;

                ct.ThrowIfCancellationRequested();
                // Built: a new commit waits for its checks (your CI) here when the app says so, before anything that runs changes.
                await WaitForChecksAsync(app, dep, request, log, ct, environment: preview?.IsEnvironment == true);
                if (vercelFor is not null)
                {
                    var facts = vercelFor.Facts(app, dep.CommitSha, dep.CommitMessage, dep.CommitAuthor, prepared.Traits);
                    foreach (var line in DescribeVercelVariables(runtimeEnv, facts)) log.Line(line);
                    runtimeEnv = VercelEnv.AddTo(runtimeEnv, VercelEnv.For(facts));
                }
                else if (app.FromRepo)
                {
                    log.Line("Vercel's variables are turned off for this app.");
                }
                var owners = await VolumeOwners.LoadAsync(db, CancellationToken.None);
                // A move's app has every volume its container here mounts, the image's declared ones among them.
                if (!moves) await KeepDeclaredVolumesAsync(db, app, prepared.Image, owners, log, server?.Deploys.Name);
                // A preview never starts on another app's volume, nor another app on a preview's: the data would be both's, and
                // removing the preview would delete it. Saves and the names above keep it from happening; this is the last word.
                if (owners.SharedWithPreview(app, app.Volumes) is { } sharedNow) throw new DeployException(SharedVolume(app, sharedNow));
                await SetStatusAsync(db, dep, DeployStatus.Starting);
                // An image Railpack built listens on PORT: the web container port, given now, so a port change needs no build.
                var unported = runtimeEnv;
                if (prepared.Railpack) runtimeEnv = WithRailpackPort(unported, PortsFor(app, prepared.Port), log);
                if (server is { } on)
                {
                    // A template's app there: its file's values made of others filled in, and where it's reached (APP_URL…).
                    Func<string, string>? words = null;
                    if (app.TemplateId is not null) (runtimeEnv, words) = await TemplateValuesAsync(app, runtimeEnv, provided, log);
                    // On a server: Gitberth's agent added, the image shipped there, and its container swapped; a new version's
                    // release command runs in its new container, before its app starts (two of its containers can't run at once).
                    outcome = await ServerDeployAsync(app, prepared, runtimeEnv, PortsFor(app, prepared.Port), dep, on,
                        ReleaseCommands.Runs(app, request.Build, prepared.Image), workDir, log, ct, words);
                    passedOnServer = outcome.Ok;
                }
                else
                {
                    // A new version's release command (B2) runs before it takes over; one that fails keeps the running version.
                    // (Not again for a rolling release that goes on after a restart: it ran before the release began.)
                    var releases = !request.Resume && ReleaseCommands.Runs(app, request.Build, prepared.Image);
                    var left = request.Resume ? [] : await ReadyVolumesAsync(app, prepared.Image, log);
                    // Files that go into a new volume get there as the swap stops the old version: its release command waits for them.
                    if (releases && left.Count == 0) await ReleaseAsync(app, prepared.Image, runtimeEnv, prepared.Railpack, log, ct);
                    outcome = await SwapAsync(app, prepared.Image, runtimeEnv, PortsFor(app, prepared.Port), (dep.Id, dep.Trigger), log, ct,
                        railpack: prepared.Railpack, mayMove: prepared.Railpack, resume: request.Resume, toFill: left, releases: releases);
                    // It listens on one other port: the web port moves there, and the swap runs once more (plan D4).
                    if (outcome.ListensOn is int moved && PortRules.WebOf(PortsFor(app, prepared.Port)) is { } was)
                    {
                        log.Step(Railpack.RailpackText.PortMoves(moved, was.ContainerPort));
                        prepared = prepared with { Port = moved, DetectedPort = moved };
                        runtimeEnv = WithRailpackPort(unported, PortsFor(app, moved), log);
                        outcome = await SwapAsync(app, prepared.Image, runtimeEnv, PortsFor(app, moved), (dep.Id, dep.Trigger), log, ct, railpack: true, mayMove: false,
                            toFill: left, releases: releases);
                    }
                }
            }
            // How the deploy's rolling release ended, on its row (none when it went live for everyone at once).
            if (!outcome.Suspended && RolloutEndOf(dep.Id, outcome) is { } rolledOut) dep.Rollout = RolloutState.ToJson(rolledOut);
            if (outcome.Suspended)
            {
                // Gitberth is stopping during the rolling release: both versions and the split stay, and it goes on once it's back.
                dep.Status = DeployStatus.RollingOut;
                log.Step("Gitberth is stopping: the rolling release goes on where it is once Gitberth is back. Both versions keep running meanwhile.");
            }
            else if (!outcome.Ok && lifetime.ApplicationStopping.IsCancellationRequested)
            {
                // Not the new version's fault: Gitberth is stopping. Counted as a failed build so it's retried.
                dep.Status = DeployStatus.Failed;
                dep.Error = restarted;
                log.Step(restarted);
            }
            else if (outcome.Ok && moves)
            {
                // A move's: its new container works there. What it runs is recorded with the app's row when the move switches it.
                app.CurrentImage = prepared.Image;
                dep.Status = DeployStatus.Succeeded;
                log.Step($"It works on {server?.Deploys.Name ?? "this host"}");
                dep.FinishedAt = DateTime.UtcNow;
                await SaveOutcomeAsync(db, dep, app);
            }
            else if (outcome.Ok)
            {
                app.CurrentImage = prepared.Image;
                app.CurrentCommit = dep.CommitSha ?? app.CurrentCommit;
                // A new version: Gitberth's edge tries its domains again (a check held them straight to it before).
                app.EdgeHeld = null;
                // Pending is what's saved now but isn't in this container (or, after a build, its image): a save while it
                // ran (ports for the next deploy, say) stays pending, and one that changed nothing it runs with leaves
                // nothing pending that it made live. Written either way, over whatever a save wrote meanwhile.
                var ran = AppService.Fingerprint(app, protector, options.Network, outcome.Networks);
                var now = await SavedFingerprintAsync(app.Id);
                app.ConfigChangePending = now is { } saved && saved.Runtime != ran.Runtime
                    || databasesStamp is not null && databases is not null && databasesStamp != await databases.StampAsync(app.Id, CancellationToken.None);
                db.Entry(app).Property(a => a.ConfigChangePending).IsModified = true;
                if (request.Build)
                {
                    var mainNow = vercelFor is null ? null : await domains.MainHostnameAsync(app.Id, CancellationToken.None);
                    app.RebuildPending = StillNeedsBuild(ran.Build, now?.Build, vercelFor is not null, vercelFor?.MainDomain, mainNow);
                    db.Entry(app).Property(a => a.RebuildPending).IsModified = true;
                }
                // [B6] What production now has from shared variables (a preview's follow its parent's), and whether that is still
                // what it should get: one changed, picked or taken off while this ran is still to be made live.
                if (sharedVariables is not null && parent is null)
                {
                    var sharedRan = SharedVariables.SharedEnv.Map(sharedTaken.Values.Where(s => !providedKeys.Contains(s.Key)), builds: true);
                    var sharedNow = SharedVariables.SharedEnv.AfterDeploy(sharedRan, sharedVariables.Applied(app), request.Build);
                    app.SharedApplied = SharedVariables.SharedEnv.Write(sharedNow, protector);
                    db.Entry(app).Property(a => a.SharedApplied).IsModified = true;
                    var still = SharedVariables.SharedEnv.Diff(await sharedVariables.WantedMapAsync(app.Id, CancellationToken.None), sharedNow);
                    if (still.Runtime) app.ConfigChangePending = true;
                    if (still.NeedsBuild)
                    {
                        app.RebuildPending = true;
                        db.Entry(app).Property(a => a.RebuildPending).IsModified = true;
                    }
                }
                app.UpdatedAt = DateTime.UtcNow;
                dep.Status = DeployStatus.Succeeded;
                // Only now that the container on it works: the web port follows, and detection's port is the new baseline.
                // The row goes by its container port, not its ID, which a save of the ports while this ran would have
                // changed: the app's TCP row on the port the image moved away from, whether or not the marker moved meanwhile.
                if (prepared.Port is int port && PortRules.WebOf(app.Ports) is { } web)
                {
                    await db.Ports.Where(p => p.AppId == app.Id && p.Protocol == "tcp" && p.ContainerPort == web.ContainerPort)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.ContainerPort, port), CancellationToken.None).InPlainWords();
                    hostPorts?.ForgetSaved();
                }
                if (prepared.DetectedPort is int detected) app.DetectedPort = detected;
                // What it runs was built from these: a build's own, or (a rollback, a recreate) those of the deploy that built its image.
                await TakeBasesAsync(db, app, dep, request.Build, prepared.Image, previousImage);
                log.Step("Deploy succeeded");
                // Saved before the domains are checked, so a slow Cloudflare never leaves a working deploy looking unfinished.
                dep.FinishedAt = DateTime.UtcNow;
                await SaveOutcomeAsync(db, dep, app);
                await RouteDomainsAsync(app, log);
                await ImageResizingAsync(prepared, log);
            }
            else if (outcome.Cancelled)
            {
                dep.Status = DeployStatus.Cancelled;
                dep.Error = "Cancelled";
                log.Step(outcome.CancelledHow is { } how ? $"Cancelled. {how}" : "Cancelled. The running container wasn't touched.");
            }
            else
            {
                dep.Status = outcome.RolledBack ? DeployStatus.RolledBack : DeployStatus.Failed;
                // Kept with the deploy, where a Read token sees it: masked as the log is.
                dep.Error = outcome.Error is { } swapError ? log.Mask(swapError) : null;
                log.Step(outcome.RolloutBack ? $"{outcome.Error} Everyone is on the running version again, and the new version was removed."
                    : outcome.OldKeptRunning ? $"The new version didn't pass its checks, so the current one kept running throughout. {outcome.Error}"
                    : outcome.RolledBack ? $"Rolled back to the previous {(app.IsCompose ? "release" : "container")}. {outcome.Error}"
                    : $"Failed: {outcome.Error}");
            }
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // Gitberth is stopping (an update or a restart), not a cancel by the user: record a failure so it's retried.
            dep.Status = DeployStatus.Failed;
            dep.Error = restarted;
            log.Step(restarted);
        }
        catch (OperationCanceledException)
        {
            dep.Status = DeployStatus.Cancelled;
            dep.Error = "Cancelled";
            log.Step("Cancelled. The running container wasn't touched.");
        }
        catch (DeploySkippedException skip)
        {
            // Nothing was built and nothing changed: the commit counts as tried (LastAttemptedCommit, saved after the
            // clone), so the watcher doesn't start it again, and the next commit is compared with the running one.
            skipped = skip.Verdict;
            dep.Status = DeployStatus.Skipped;
            dep.SkipReason = skip.Verdict.Reason;
            log.Step($"Skipped: {LowerFirst(skip.Verdict.Reason)}.");
            log.Line(app.CurrentCommit is { Length: >= 7 } running
                ? $"Nothing was built, and {app.Name} keeps running {running[..7]}. Deploy it by hand to build this commit anyway."
                : $"Nothing was built, and {app.Name} keeps running its current version. Deploy it by hand to build this commit anyway.");
        }
        catch (DeployException ex)
        {
            dep.Status = DeployStatus.Failed;
            // Railpack's and docker's own words reach it: masked with the deploy's secret values, as the log is.
            dep.Error = log.Mask(ex.Message);
            log.Step("Failed: " + ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Deploy {DeploymentId} failed unexpectedly", dep.Id);
            dep.Status = DeployStatus.Failed;
            dep.Error = log.Mask(ex.Message);
            log.Step("Unexpected error: " + ex.Message);
        }
        finally
        {
            // A server's new container that passed its checks runs as the app, the one before it stopped: what failed after
            // that is said, but the deploy stays one that worked, or the next look at the app would put the one before back.
            if (passedOnServer && dep.Status != DeployStatus.Succeeded)
            {
                log.Line($"warning: the new container works and runs as the app, but this deploy didn't finish recording it: {dep.Error ?? dep.Status.ToString()}");
                dep.Status = DeployStatus.Succeeded;
                dep.Error = null;
            }
            // One that didn't take over leaves the tags its builds wrote as it found them: a later start from one (a settings
            // change, a scheduled restart, a rollback) never starts the image that didn't take over.
            // A rolling release that goes on after a restart keeps its tags and isn't over: no end is saved.
            var suspended = dep.Status == DeployStatus.RollingOut;
            if (dep.Status != DeployStatus.Succeeded && !suspended) await PutTagsBackAsync(dep, app, log);
            ForgetTags(dep);
            if (!suspended) dep.FinishedAt = DateTime.UtcNow;
            await SaveOutcomeAsync(db, dep, app);
            hub.Close(dep.Id);
            DeployPaths.TryDeleteDirectory(workDir);
        }

        // Gitberth is stopping in the middle of the deploy's rolling release: it isn't over, and goes on once Gitberth is back.
        if (dep.Status == DeployStatus.RollingOut) return;
        // A preview's commit that didn't make it to production: production follows its branch again, unless a newer
        // promote waits to run. Asked once this one's outcome is saved.
        if (dep.Trigger == DeployTrigger.Promote && dep.Status != DeployStatus.Succeeded) await ForgetPromotionAsync(db, dep);
        Audited(app, dep, previousCommit, builtWithRailpack);
        await ReportAsync(started: false, dep, skipped?.Kind);
        if (dep.Status == DeployStatus.Succeeded && !moves)
        {
            if (app.IsCompose) await PruneComposeAsync(db, app, dep.Id);
            else await PruneImagesAsync(db, app);
        }
    }

    // The deploy's start, in the audit log, as the one who asked for it (the queue runs it as them).
    private void Started(AppDefinition app, Deployment dep, bool noCache)
    {
        if (audit is null) return;
        var changes = new List<Audit.AuditChange> { new("Trigger", null, Audit.AuditText.Trigger(dep)) };
        if (dep.CommitSha is { Length: >= 7 } sha) changes.Add(new("Commit", null, sha[..7]));
        if (dep.ImageTag is { Length: > 0 } image) changes.Add(new("Image", null, image));
        if (noCache) changes.Add(new("Build cache", null, "not used"));
        if (dep.HookName is { } hook) changes.Add(new("Deploy hook", null, hook));
        audit.Record(new Audit.AuditEntry("app.deploy.started", Audit.AuditText.Started(app.Name, dep))
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Target = $"deploy #{Audit.AuditText.N(dep.Id)}",
            Correlation = Audit.AuditCorrelation.ForDeployment(dep.Id),
            Changes = changes,
        });
    }

    // How the deploy ended, in the audit log, as the one who asked for it (the queue runs it as them).
    /// <param name="railpack">The image was built with Railpack: the entry says which.</param>
    private void Audited(AppDefinition app, Deployment dep, string? previousCommit, bool railpack = false)
    {
        if (audit is null) return;
        var (action, summary, outcome) = Audit.AuditText.Ended(app.Name, dep);
        var changes = new List<Audit.AuditChange> { new("Trigger", null, Audit.AuditText.Trigger(dep)) };
        if (dep.Status == DeployStatus.Succeeded && dep.CommitSha is { Length: >= 7 } sha)
            changes.Add(new("Commit", previousCommit is { Length: >= 7 } before ? before[..7] : null, sha[..7]));
        if (dep.Status == DeployStatus.Succeeded && dep.ImageTag is { Length: > 0 } image) changes.Add(new("Image", null, image));
        if (railpack) changes.Add(new("Built with", null, $"Railpack {Railpack.RailpackRelease.Version}"));
        if (dep.NoCache) changes.Add(new("Build cache", null, "not used"));
        if (dep.FinishedAt is { } finished && dep.StartedAt is { } started)
            changes.Add(new("Took", null, $"{Math.Max(1, (int)(finished - started).TotalSeconds)} s"));
        audit.Record(new Audit.AuditEntry(action, summary)
        {
            Outcome = outcome,
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Target = $"deploy #{Audit.AuditText.N(dep.Id)}",
            Correlation = Audit.AuditCorrelation.ForDeployment(dep.Id),
            Changes = changes,
        });
    }

    private static string LowerFirst(string text) =>
        text.Length > 1 && char.IsUpper(text[0]) && !char.IsUpper(text[1]) ? char.ToLowerInvariant(text[0]) + text[1..] : text;

    /// <summary>
    /// The base images of what the app runs now that this deploy worked: its build's; for a deploy without a build that runs
    /// another image (a rollback), those of the newest deploy that built that image, when one kept them. What was told or
    /// tried for a newer build of the same tag stays, so the same new build is never told twice.
    /// </summary>
    private static async Task TakeBasesAsync(GitberthDb db, AppDefinition app, Deployment dep, bool built, string image, string? previousImage)
    {
        string? used;
        if (built) used = dep.BaseImages;
        else if (image != previousImage)
            used = await db.Deployments.AsNoTracking().Where(d => d.AppId == app.Id && d.ImageTag == image && d.Status == DeployStatus.Succeeded && d.BaseImages != null)
                .OrderByDescending(d => d.Id).Select(d => d.BaseImages).FirstOrDefaultAsync(CancellationToken.None);
        else return;
        if (used is null && !built) return;
        var before = Images.BaseImages.Read(app.BaseImages);
        app.BaseImages = Images.BaseImages.Write(Images.BaseImages.Read(used).Select(b =>
            before.FirstOrDefault(o => o.Reference == b.Reference && o.Service == b.Service) is { } had ? b with { Told = had.Told, Tried = had.Tried } : b).ToList());
    }

    /// <summary>
    /// What the deploy sets from databases: production's own (Settings › Databases), or a preview's own, made now when it has
    /// none yet (empty, or a copy of production's, as its parent's Settings › Previews says). One that should be there but
    /// can't be made stops the deploy before anything is built; the next deploy tries again.
    /// </summary>
    /// <param name="usable">The repo's GitHub variables the deploy can use.</param>
    private async Task<IReadOnlyList<Databases.ProvidedVariable>> DatabaseValuesAsync(AppDefinition app, AppDefinition? parent, IReadOnlyList<RepoVariable> usable,
        DeployLog log, CancellationToken ct, Apps.EnvTarget? target = null)
    {
        try
        {
            if (parent is null) return await databases!.ValuesAsync(app.Id, CancellationToken.None, server: app.OnServer);
            // What production gets: the parent's own values for every deploy and for production, over the repo's GitHub ones.
            var production = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in usable) production[v.Name] = v.Value;
            foreach (var v in Apps.EnvScopes.ForDeploy(parent.EnvVars, preview: false))
                if (protector.TryUnprotect(v.ProtectedValue) is { Length: > 0 } value) production[v.Key] = value;
            // The names the preview (or environment) has a value of its own for: never replaced by a database of its own.
            var own = target ?? Apps.EnvTarget.Preview;
            var forPreviews = parent.EnvVars.Where(v => own.Owns(v.Scope, v.Environment) && protector.TryUnprotect(v.ProtectedValue).Length > 0)
                .Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return await databases!.ForPreviewAsync(app, parent, production, forPreviews, log, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new DeployException(ex.Message);
        }
    }

    // A promote that didn't work lets production follow its branch again (RepoWatcher); when that can't be saved now, the
    // watcher does it on its next look.
    private async Task ForgetPromotionAsync(GitberthDb db, Deployment dep)
    {
        try
        {
            await RepoWatcher.ForgetUnheldPromotionAsync(db, dep.AppId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't let app {AppId} follow its branch again after deploy {DeploymentId}", dep.AppId, dep.Id);
        }
    }

    /// <summary>
    /// Why a preview isn't deployed with its volumes as its copy of the parent's leaves them
    /// (<see cref="Previews.PreviewCopy.SyncVolumes"/>), or null: one would be another app's
    /// (<see cref="VolumeOwners.SharedWithPreview"/>), or one it doesn't have yet would be a volume Docker has already,
    /// which holds another app's data, or a removed app's.
    /// </summary>
    private async Task<string?> PreviewVolumesProblemAsync(GitberthDb db, AppDefinition preview, AppDefinition parent)
    {
        var after = Previews.PreviewCopy.VolumesAfterSync(preview.Volumes, parent.Volumes);
        if ((await VolumeOwners.LoadAsync(db, CancellationToken.None)).SharedWithPreview(preview, after) is { } shared) return SharedVolume(preview, shared);
        var added = after.Where(v => preview.Volumes.All(o => o.Source != v.Source)).Select(v => v.Source).Distinct(StringComparer.Ordinal).ToList();
        // On a server a volume is its container's own, new with it, never one by its name: none there can be someone else's.
        if (added.Count == 0 || preview.OnServer) return null;
        if (await _docker.VolumeNamesAsync(CancellationToken.None) is not { } existing)
            return "Docker didn't say which volumes it has, so the preview's new volumes can't be checked, and it isn't started. Deploy it again in a moment.";
        return added.FirstOrDefault(s => existing.Contains(VolumeNames.Resolve(preview.Slug, s))) is { } taken ? TakenVolume(preview, taken) : null;
    }

    /// <summary>
    /// Each VOLUME the image declares that none of the app's mounts covers becomes a named volume of its own, saved in its
    /// settings (<see cref="DeclaredVolumes"/>), before its container is made: otherwise Docker gives the new container an
    /// empty anonymous volume and leaves the old one's behind. Saved on its own, at once, so the rest of the app's changes
    /// still wait for the swap to work; read back into this deploy's copy, so what it runs matches what's saved. A name
    /// another app has, or that a preview of this one would then share (<see cref="VolumeOwners.ClashOf"/>), gets a number;
    /// so does a preview's new one that Docker has already, which holds another app's data, or a removed app's. An app on a
    /// server (<paramref name="onServer"/>, its name) gets it as a volume of its new container there, made by the swap.
    /// </summary>
    private async Task KeepDeclaredVolumesAsync(GitberthDb db, AppDefinition app, string image, VolumeOwners owners, DeployLog log, string? onServer = null)
    {
        var declared = await _docker.ImageVolumesAsync(image, CancellationToken.None);
        // A path the app has a tmpfs at is mounted already (a preview's are its parent's, copied before this).
        var tmpfs = (Apps.GitExtras.Parse(app.RuntimeExtras)?.Tmpfs ?? []).Select(t => t.Target).ToList();
        var existing = app.IsPreview && DeclaredVolumes.Missing(app.Volumes, declared, tmpfs: tmpfs).Count > 0
            ? await _docker.VolumeNamesAsync(CancellationToken.None)
                ?? throw new DeployException("Docker didn't say which volumes it has, so the volumes the image declares can't be named yet. Deploy it again in a moment.")
            : null;
        var added = DeclaredVolumes.Missing(app.Volumes, declared,
            (source, sources) => owners.ClashOf(app, source, sources) is not null || existing?.Contains(VolumeNames.Resolve(app.Slug, source)) == true, tmpfs);
        if (added.Count == 0) return;
        await using (var save = await dbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            foreach (var v in added) v.AppId = app.Id;
            save.Volumes.AddRange(added);
            await save.SaveChangesAsync(CancellationToken.None);
        }
        // A query, not the navigation's Load, which skips a collection that's loaded already: tracked, they join app.Volumes.
        await db.Volumes.Where(v => v.AppId == app.Id).LoadAsync(CancellationToken.None);
        foreach (var v in added)
            log.Line(onServer is null
                ? $"The image declares VOLUME {v.Target}: it's kept in the volume {VolumeNames.Resolve(app.Slug, v.Source)}, so its data stays from one deploy to the next (Settings › Volumes)."
                : $"The image declares VOLUME {v.Target}: the app gets a volume there (Settings › Volumes), made with its new container on {onServer}, so its data stays from one deploy to the next once it's made.");
    }

    /// <summary>Why a deploy stops when a preview would share a volume with another app (<see cref="VolumeOwners.SharedWithPreview"/>).</summary>
    private static string SharedVolume(AppDefinition app, VolumeOwners.Clash shared) => app.IsPreview
        ? $"The volume {shared.Source} would be {shared.Name}, which is also {shared.Who}'s, so the preview isn't started: a preview never shares a volume with another app. Remove the preview: it comes back under another name with its next commit."
        : $"The volume {shared.Source} would be {shared.Name}, which is also {shared.Who}'s, so {app.Name} isn't started with it: a preview never shares a volume with another app. Remove that preview: it comes back under another name with its next commit.";

    /// <summary>Why a preview's deploy stops when a volume it doesn't have yet would be one Docker has already.</summary>
    private static string TakenVolume(AppDefinition preview, string source) =>
        $"The volume {source} would be {VolumeNames.Resolve(preview.Slug, source)}, which Docker has already, so the preview isn't started: that volume holds another app's data, or a removed app's. Remove the preview: it comes back under another name with its next commit.";

    /// <summary>Tells the reporter (GitHub) about a deploy. Whatever goes wrong there is logged, never the deploy's problem.</summary>
    private async Task ReportAsync(bool started, Deployment dep, SkipKind? skip = null)
    {
        if (reporter is null) return;
        var report = new DeployReport(dep.AppId, dep.Id, dep.Trigger, dep.CommitSha, started ? DeployStatus.Building : dep.Status, dep.Error, skip) { HookName = dep.HookName };
        using var timeout = new CancellationTokenSource(ReportTimeout);
        try
        {
            if (started) await reporter.StartedAsync(report, timeout.Token);
            else await reporter.FinishedAsync(report, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't report deploy {DeploymentId}", dep.Id);
        }
    }

    // Where generated Dockerfiles make the app listen. A GitHub variable shared by the repo's apps doesn't move it.
    private static readonly HashSet<string> ListenerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PORT", "HOST", "HOSTNAME", "ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS",
    };

    /// <summary>
    /// Saves the deploy. When something changed the app underneath (its settings saved, or the app deleted, during the
    /// deploy), the deployment's own outcome is still saved, so a deploy can never stay "in progress".
    /// </summary>
    private async Task SaveOutcomeAsync(GitberthDb db, Deployment dep, AppDefinition app)
    {
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
            return;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Couldn't save deploy {DeploymentId} together with its app; saving its outcome on its own", dep.Id);
        }
        try
        {
            db.ChangeTracker.Clear();
            await db.Deployments.Where(d => d.Id == dep.Id).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, dep.Status)
                .SetProperty(d => d.Error, dep.Error)
                .SetProperty(d => d.StartedAt, dep.StartedAt)
                .SetProperty(d => d.FinishedAt, dep.FinishedAt)
                .SetProperty(d => d.CommitSha, dep.CommitSha)
                .SetProperty(d => d.CommitMessage, dep.CommitMessage)
                .SetProperty(d => d.CommitAuthor, dep.CommitAuthor)
                .SetProperty(d => d.ImageTag, dep.ImageTag)
                .SetProperty(d => d.SkipReason, dep.SkipReason)
                .SetProperty(d => d.BaseImages, dep.BaseImages)
                .SetProperty(d => d.NoCache, dep.NoCache), CancellationToken.None).InPlainWords();
            await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.CurrentImage, app.CurrentImage)
                .SetProperty(a => a.CurrentCommit, app.CurrentCommit)
                .SetProperty(a => a.LastAttemptedCommit, app.LastAttemptedCommit)
                .SetProperty(a => a.ConfigChangePending, app.ConfigChangePending)
                .SetProperty(a => a.RebuildPending, app.RebuildPending)
                .SetProperty(a => a.SharedApplied, app.SharedApplied)
                .SetProperty(a => a.DetectedKind, app.DetectedKind)
                .SetProperty(a => a.DetectedSummary, app.DetectedSummary)
                .SetProperty(a => a.DetectedFunctions, app.DetectedFunctions)
                .SetProperty(a => a.VercelSwitches, app.VercelSwitches)
                .SetProperty(a => a.BaseImages, app.BaseImages)
                .SetProperty(a => a.DetectedPort, app.DetectedPort), CancellationToken.None).InPlainWords();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't save the outcome of deploy {DeploymentId}", dep.Id);
        }
    }

    /// <summary>The app's settings as they're saved now (<see cref="AppService.Fingerprint"/>); null when the app is gone.</summary>
    private async Task<(string Runtime, string Build)?> SavedFingerprintAsync(int appId)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var app = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.EnvVars).Include(a => a.Volumes).Include(a => a.Networks).AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == appId, CancellationToken.None);
        return app is null ? null : AppService.Fingerprint(app, protector, options.Network);
    }

    /// <summary>
    /// The kept copy of the repo's GitHub variables goes with its last app. Deleting that app while this deploy read the
    /// variables could otherwise leave a copy behind, so the deploy checks too after writing it.
    /// </summary>
    private async Task ForgetVariablesIfDeletedAsync(GitberthDb db, AppDefinition app)
    {
        var (owner, repo) = (app.Owner.ToLowerInvariant(), app.Repo.ToLowerInvariant());
        if (!await db.Apps.AsNoTracking().AnyAsync(a => a.Owner.ToLower() == owner && a.Repo.ToLower() == repo, CancellationToken.None))
            await repoVariables.ForgetAsync(app.Owner, app.Repo, CancellationToken.None);
    }

    /// <param name="Image">The image to run.</param>
    /// <param name="Port">The container port to publish instead of the app's own, because the app now listens elsewhere.</param>
    /// <param name="DetectedPort">The port detection gave, saved as the app's new baseline once the deploy works.</param>
    /// <param name="Traits">What the image's build found out about the app.</param>
    /// <param name="Railpack">Railpack built the image: its container gets PORT, and a Command runs through its bash -c.</param>
    /// <param name="Images">Its routing has vercel.json's images: /_vercel/image needs Gitberth's image helpers.</param>
    private sealed record Prepared(string Image, int? Port, int? DetectedPort, AppTraits Traits, bool Railpack = false, bool Images = false);

    /// <summary>
    /// A recreate or rollback: the image that's there, and what its build found out. One built before the app's port moved
    /// listens on its own port.
    /// </summary>
    private async Task<Prepared> PrepareImageAsync(AppDefinition app, DeployRequest request, Deployment dep, DeployLog log)
    {
        var image = request.Image ?? app.CurrentImage ?? throw new DeployException("There's no image yet. Deploy the app first.");
        dep.ImageTag = image;
        if (!request.Resume) log.Step($"Recreating the container from {image}");
        if (!await _docker.ImageExistsAsync(image, CancellationToken.None))
            throw new DeployException($"Image {image} no longer exists. Deploy to rebuild it.");
        var labels = await _docker.ImageLabelsAsync(image, CancellationToken.None);
        var traits = AppTraits.FromLabels(labels);
        // An image from before Gitberth kept these (a rollback to an old deploy) is told what the current one was built with.
        if (traits is null && app.CurrentImage is { } current && current != image
            && AppTraits.FromLabels(await _docker.ImageLabelsAsync(current, CancellationToken.None)) is { } now)
        {
            traits = now;
            log.Line($"{image} was built before Gitberth kept what a build finds out about the app, so it gets the variables {current} was built for.");
        }
        traits ??= AppTraits.None;
        // An image Railpack built listens on the PORT it's given (or wherever its app does, which a deploy moved the web port
        // to): its label only says the port it was built for, so the web port doesn't follow it.
        var railpack = labels.GetValueOrDefault(ImageLabels.Builder) == "railpack";
        if (!railpack && int.TryParse(labels.GetValueOrDefault(ImageLabels.Port), out var port) && port is > 0 and < 65536
            && Follow(app.Ports, app.DetectedPort, app.DetectedKind, port) is { } follow)
        {
            log.Step($"{image} listens on port {follow.To}, so the web port follows it");
            return new Prepared(image, follow.To, follow.To, traits);
        }
        return new Prepared(image, null, null, traits, railpack);
    }

    /// <summary>Where Vercel's variables say the app lives, and whether it's the production deploy; null when they're off for the app.</summary>
    /// <param name="ProductionDomain">A preview's parent's main domain.</param>
    /// <param name="PullRequest">A pull request's preview: its number.</param>
    /// <param name="Branch">The branch the commit comes from, when it isn't the app's: a promoted preview's.</param>
    /// <param name="TargetEnv">An environment's deploy: its name, for VERCEL_TARGET_ENV (staging), as Vercel's custom environments have it.</param>
    private sealed record VercelContext(string? MainDomain, bool Production, string? ProductionDomain = null, int? PullRequest = null, bool Preview = false,
        string? Branch = null, string? TargetEnv = null)
    {
        public DeployFacts Facts(AppDefinition app, string? sha, string? message, string? author, AppTraits traits)
        {
            var branch = Branch is { Length: > 0 } b ? b : app.Branch;
            return RepoRef.Of(app.Owner, app.Repo) switch
            {
                // A GitLab project: its namespace as the owner, as Vercel has it for a GitLab repo.
                GitLabRepoRef project => new(MainDomain, project.Namespace, project.Project, branch, sha, message, author, traits, Production, ProductionDomain,
                    PullRequest, Preview, TargetEnv: TargetEnv, Provider: "gitlab"),
                // (builder A) Bitbucket as Vercel has it; Forgejo, Gitea and plain Git under names of their own.
                BitbucketRepoRef bitbucket => new(MainDomain, bitbucket.Workspace, bitbucket.Slug, branch, sha, message, author, traits, Production, ProductionDomain,
                    PullRequest, Preview, TargetEnv: TargetEnv, Provider: "bitbucket"),
                GiteaRepoRef gitea => new(MainDomain, gitea.Owner, gitea.Repo, branch, sha, message, author, traits, Production, ProductionDomain,
                    PullRequest, Preview, TargetEnv: TargetEnv, Provider: GitHostWords.NameOf(app.Owner).ToLowerInvariant()),
                PlainGitRepoRef plain => new(MainDomain, "", plain.RepoName, branch, sha, message, author, traits, Production, ProductionDomain,
                    PullRequest, Preview, TargetEnv: TargetEnv, Provider: "git"),
                _ => new(MainDomain, app.Owner, app.Repo, branch, sha, message, author, traits, Production, ProductionDomain, PullRequest, Preview, TargetEnv: TargetEnv),
            };
        }
    }

    /// <summary>
    /// The branch of the preview a promote builds (a pull request's own branch), for VERCEL_GIT_COMMIT_REF: as on Vercel,
    /// a promoted deployment keeps the branch its commit came from. Null when that preview is gone.
    /// </summary>
    private static Task<string?> PromotedBranchAsync(GitberthDb db, int appId, string gitRef) =>
        db.Previews.AsNoTracking().Where(p => p.ParentAppId == appId && p.Ref == gitRef).Select(p => (string?)p.Branch)
            .FirstOrDefaultAsync(CancellationToken.None);

    /// <summary>Whether the app deploys the repo's default branch, which is production on Vercel; any other branch is a preview there.</summary>
    private async Task<bool> IsProductionBranchAsync(AppDefinition app)
    {
        try
        {
            var remote = await git.LsRemoteAsync(RepoRef.Of(app.Owner, app.Repo), CancellationToken.None);
            watch.RecordDefaultBranch(app.Owner, app.Repo, remote.DefaultBranch);
        }
        catch (GitException)
        {
            // GitHub (or GitLab) can't be reached: the default branch the watcher saw last, else production.
        }
        return watch.DefaultBranch(app.Owner, app.Repo) is not { } main || main == app.Branch;
    }

    /// <summary>What the deploy log says about Vercel's variables, given the deploy's other variables (which win).</summary>
    internal static IEnumerable<string> DescribeVercelVariables(IReadOnlyList<EnvValue> env, DeployFacts facts)
    {
        var copies = facts.Traits.Prefix is { } prefix ? $", also as {prefix}VERCEL_…" : "";
        var environment = facts.Production ? "production" : facts.Preview ? "preview" : $"preview, because {facts.Branch} isn't the repo's default branch";
        var url = env.FirstOrDefault(e => e.Key == "VERCEL_URL")?.Value ?? (facts.Traits.ChecksVercel ? null : facts.MainDomain);
        // A preview's production URL is its parent's main domain.
        var productionUrl = facts.Preview ? facts.ProductionDomain : facts.MainDomain;
        yield return url is not null
            ? $"Vercel's variables are set, with VERCEL_URL={url} and VERCEL_ENV={environment}{copies}."
            : productionUrl is { } main
                ? $"Vercel's variables are set, with VERCEL_PROJECT_PRODUCTION_URL={main} and VERCEL_ENV={environment}{copies}. VERCEL_URL isn't: "
                    + (facts.MainDomain is null ? "the preview has no domain of its own."
                        : "the app's code checks process.env.VERCEL, and code like that takes VERCEL_URL to mean it runs on Vercel.")
                : $"Vercel's variables are set, with VERCEL_ENV={environment}{copies}. VERCEL_URL isn't, because Gitberth doesn't route a domain to the app.";
        var own = env.FirstOrDefault(e => VercelEnv.AuthUrlKeys.Contains(e.Key));
        if (own is not null && facts.MainDomain is { } domain && IsLocal(own.Value))
            yield return $"warning: {own.Key} is {own.Value}, from the app's settings or GitHub, so sign-in links point there. Remove it, and Gitberth sets AUTH_URL and NEXTAUTH_URL to https://{domain}.";
        if (!facts.Traits.AuthJs || own is not null) yield break;
        yield return facts.MainDomain is { } address
            ? $"The app signs people in with Auth.js, so AUTH_URL and NEXTAUTH_URL are https://{address}, its main domain."
            : "warning: the app signs people in with Auth.js, which needs its public address, but it has no domain. Add one, or set AUTH_URL.";
    }

    private static bool IsLocal(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host == "0.0.0.0");

    /// <summary>The ports to publish: copies of the app's, with the web port moved when the app now listens elsewhere.</summary>
    private static List<PortMapping> PortsFor(AppDefinition app, int? port)
    {
        var web = PortRules.WebOf(app.Ports);
        return app.Ports.OrderBy(p => p.Id)
            .Select(p => new PortMapping
            {
                Id = p.Id, AppId = p.AppId, Access = p.Access, HostIp = p.HostIp, HostPort = p.HostPort, Protocol = p.Protocol, IsWeb = p.IsWeb,
                ContainerPort = p == web && port is int moved ? moved : p.ContainerPort,
            })
            .ToList();
    }

    /// <summary>What a build fetches when it isn't the app's branch tip.</summary>
    /// <param name="Ref">A preview's ref (refs/pull/12/head, refs/heads/feature); null: the app's branch.</param>
    /// <param name="Commit">
    /// The exact commit to build: a promoted preview's (with <paramref name="Ref"/>), or, without a ref, one of the app's own
    /// branch asked for by name, which is built only when it's on the branch or production ran it before. Null: the tip.
    /// </param>
    /// <param name="Promoted">Production builds a preview's commit.</param>
    /// <param name="From">
    /// Where <paramref name="Ref"/> is fetched from when it isn't the app's repo: a Bitbucket pull request's fork, which
    /// alone has its commits. Null: the app's repo.
    /// </param>
    private sealed record BuildSource(string? Ref, string? Commit, bool Promoted, RepoRef? From = null)
    {
        /// <summary>The branch's newest commit is what's built: what the watcher knows about the branch follows it.</summary>
        public bool FollowsBranch => !Promoted && Commit is null;

        /// <summary>What the ignored build step is given, when an automatic deploy asks it: the deploy's variables and Vercel's facts.</summary>
        public SkipContext? Asking { get; init; }
    }

    /// <summary>What an ignored build step gets: the deploy's variables for its environment (a fork's preview's without secrets), and what Vercel's variables say.</summary>
    /// <param name="Vercel">Null when Vercel's variables are off for the app: the step still gets VERCEL_ENV and VERCEL_GIT_*.</param>
    private sealed record SkipContext(IReadOnlyList<EnvValue> Env, VercelContext? Vercel);

    /// <summary>The app's own branch as a ref (refs/heads/main): with a commit, a deploy of one commit of it, asked for by name.</summary>
    public static string OwnBranchRef(AppDefinition app) => "refs/heads/" + app.Branch;

    /// <summary>
    /// The whole SHA of a commit production was asked to build by name (deploy_app's commit): one production ran before (a
    /// deploy of it succeeded: its branch's, or a promoted preview's), or one on the app's branch, which is told by reading
    /// the branch's history without its files. Anything else, such as a fork's commit that GitHub serves by its SHA too, is
    /// refused: production only ever builds its own branch.
    /// </summary>
    /// <exception cref="GitException">It isn't on the branch ("That commit isn't on main."), or the branch couldn't be read.</exception>
    private async Task<string> CommitOfBranchAsync(GitberthDb db, AppDefinition app, Deployment dep, string asked, string workDir, DeployLog log, CancellationToken ct)
    {
        if (!GitClient.IsSha(asked)) throw new GitException($"'{asked}' isn't a commit.");
        var ran = await db.Deployments.AsNoTracking()
            .Where(d => d.AppId == app.Id && d.Id != dep.Id && d.Status == DeployStatus.Succeeded && d.CommitSha != null)
            .Select(d => d.CommitSha!).Distinct().ToListAsync(CancellationToken.None);
        if (ran.FirstOrDefault(sha => sha.StartsWith(asked, StringComparison.OrdinalIgnoreCase)) is { } before)
        {
            log.Line($"{before[..Math.Min(7, before.Length)]} ran in production before, so it can be built again.");
            return before;
        }
        log.Line($"Checking that {asked} is on {app.Branch}");
        var history = Path.Combine(workDir, "history");
        try
        {
            return await git.CommitOnBranchAsync(RepoRef.Of(app.Owner, app.Repo), app.Branch, asked, history, ct)
                ?? throw new GitException($"That commit isn't on {app.Branch}.");
        }
        finally
        {
            DeployPaths.TryDeleteDirectory(history);
        }
    }

    /// <param name="gitHubKeys">Which of <paramref name="buildEnv"/> come from the repo's GitHub variables rather than the app's own.</param>
    /// <param name="vercelFor">What Vercel's variables tell the app; null when they're off for it.</param>
    /// <param name="runtimeKeys">Every name the app or the repo sets, build-time or not: those win over Vercel's during the build too.</param>
    /// <param name="railpackValues">The app's RAILPACK_ values, which a Railpack build gets whatever their mark.</param>
    /// <param name="fetch">What to fetch, when it isn't the app's branch tip.</param>
    private async Task<Prepared> BuildAsync(GitberthDb db, AppDefinition app, Deployment dep, List<EnvValue> buildEnv, IReadOnlySet<string> gitHubKeys,
        VercelContext? vercelFor, IReadOnlyList<string> runtimeKeys, IReadOnlyList<EnvValue> railpackValues, BuildSource fetch, string workDir, DeployLog log,
        CancellationToken ct)
    {
        var (commit, srcDir) = await FetchSourceAsync(db, app, dep, fetch, workDir, log, ct);
        var buildDir = Path.Combine(workDir, "build");
        Directory.CreateDirectory(buildDir);

        var appDir = app.Subdirectory?.Trim().Trim('/') ?? "";
        var folder = Inside(srcDir, appDir) ?? throw new DeployException($"The subfolder '{app.Subdirectory}' doesn't exist {Where(app)}.");

        // Vercel's variables are there while it builds too (front ends build NEXT_PUBLIC_VERCEL_URL in). What the build
        // finds out goes on the image, so a later recreate from it sets the same ones. A framework its build settings name
        // counts where its vercel.json names none.
        var traits = VercelEnv.Detect(folder, srcDir, Apps.BuildSettings.FromJson(app.BuildSettings).Framework);
        return await BuildFetchedAsync(db, app, dep, commit, srcDir, appDir, folder, traits, buildEnv, gitHubKeys, vercelFor, runtimeKeys, railpackValues, buildDir,
            log, ct);
    }

    /// <summary>
    /// The deploy's source: the clone or fetch of what it builds into &lt;work&gt;/src, its commit recorded on the deploy (and
    /// as the app's last attempt), the build filters asked whether to skip it, and GitHub told a build started.
    /// </summary>
    private async Task<(CommitInfo Commit, string SrcDir)> FetchSourceAsync(GitberthDb db, AppDefinition app, Deployment dep, BuildSource fetch, string workDir,
        DeployLog log, CancellationToken ct)
    {
        // An uploaded app's source is its upload, unpacked as safely as it was when it came.
        if (app.FromUpload) return await FetchUploadAsync(db, app, dep, fetch.Commit, workDir, log, ct);
        DeployPaths.TryDeleteDirectory(workDir);
        var srcDir = Path.Combine(workDir, "src");
        Directory.CreateDirectory(workDir);

        await SetStatusAsync(db, dep, DeployStatus.Cloning);
        log.Step(fetch switch
        {
            { Promoted: true, Commit: { Length: >= 7 } sha } => $"Fetching {sha[..7]} of {app.RepoFullName} from {fetch.Ref}, the preview promoted to production",
            { Ref: { } named, From: { } fork } => $"Fetching {fork.FullName} ({named}), the fork the pull request comes from",
            { Ref: { } named } => $"Fetching {app.RepoFullName} ({named})",
            { Commit: { Length: >= 7 } asked } => $"Fetching {asked[..Math.Min(asked.Length, 12)]} of {app.RepoFullName} ({app.Branch})",
            _ => $"Cloning {app.RepoFullName} ({app.Branch})",
        });
        CommitInfo commit;
        try
        {
            var repo = RepoRef.Of(app.Owner, app.Repo);
            commit = fetch.Ref is { } gitRef ? await git.FetchAsync(fetch.From ?? repo, gitRef, fetch.Commit, srcDir, log.Line, ct)
                : fetch.Commit is { } asked ? await git.FetchAsync(repo, OwnBranchRef(app), await CommitOfBranchAsync(db, app, dep, asked, workDir, log, ct), srcDir, log.Line, ct)
                : await git.CloneAsync(repo, app.Branch, srcDir, log.Line, ct);
        }
        catch (GitException ex)
        {
            throw new DeployException(ex.Message);
        }
        dep.CommitSha = commit.Sha;
        dep.CommitMessage = commit.Subject.Length > 500 ? commit.Subject[..500] : commit.Subject;
        dep.CommitAuthor = commit.Author;
        // Only a build of the branch's newest commit tells the watcher about the branch. A promoted preview's commit isn't
        // the branch's, and neither need one asked for by name (an earlier one, say): what the watcher knows stays as it was,
        // so it doesn't deploy the branch's tip straight over it, and a build that fails never makes the tip look untried. A
        // new commit on the branch is deployed as usual.
        if (fetch.FollowsBranch) app.LastAttemptedCommit = commit.Sha;
        // Saved now, so a restart during the build still knows which commit was being tried.
        await db.SaveChangesAsync(CancellationToken.None);
        log.Step($"Commit {commit.Sha[..7]} by {commit.Author}: {commit.Subject}");
        // What its vercel.json says about when a commit deploys by itself (its ignoreCommand, git.deploymentEnabled): production
        // keeps it for its Settings tab and its previews, whatever started the deploy.
        var switches = Inside(srcDir, app.Subdirectory?.Trim().Trim('/') ?? "") is { } appFolder ? VercelGit.Load(appFolder) : VercelGit.None;
        if (app.ParentAppId is null) app.VercelSwitches = switches.ToJson();
        // Before GitHub hears of a build: a skipped commit never gets a pending status, only the success its skip reports.
        if (BuildFilters.CanSkip(dep.Trigger) && await SkipVerdictAsync(app, commit, srcDir, switches, log, ct, fetch) is { } skip) throw new DeploySkippedException(skip);
        await ReportAsync(started: true, dep);
        return (commit, srcDir);
    }

    // The build of a fetched commit into one image (a Git app that isn't a Compose one).
    private async Task<Prepared> BuildFetchedAsync(GitberthDb db, AppDefinition app, Deployment dep, CommitInfo commit, string srcDir, string appDir, string folder,
        AppTraits traits, List<EnvValue> buildEnv, IReadOnlySet<string> gitHubKeys, VercelContext? vercelFor, IReadOnlyList<string> runtimeKeys,
        IReadOnlyList<EnvValue> railpackValues, string buildDir, DeployLog log, CancellationToken ct)
    {
        var vercel = vercelFor is null
            ? []
            : VercelEnv.ForBuild(vercelFor.Facts(app, commit.Sha, dep.CommitMessage, commit.Author, traits));
        var vercelKeys = vercel.Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        buildEnv = VercelEnv.AddTo(buildEnv, vercel, runtimeKeys);
        // A pull request from a fork is someone else's code: its build starts from registries' images only (--pull, and never
        // this host's copy of one: Gitberth's builds of other apps are only here), and stays off the host's network and the
        // names of Gitberth's containers. Railpack doesn't build it: its builds run where those containers are reachable.
        var fork = app.ParentAppId is not null && await db.Previews.AsNoTracking().AnyAsync(p => p.AppId == app.Id && p.FromFork, ct);
        // vercel.json's cron jobs travel with the image too, so a rollback runs the jobs of the image it goes back to.
        var (cronLabel, cronWarnings) = CronJobs.ForBuild(srcDir, appDir);
        foreach (var warning in cronWarnings) log.Line("warning: " + warning);
        if (cronLabel is not null)
            log.Step($"Cron jobs from vercel.json: {string.Join(", ", CronJobs.FromLabel(cronLabel).Select(j => $"{j.Path} ({j.Schedule})"))}");

        var volumeTargets = app.Volumes.Select(v => v.Target).ToList();
        // In a Dockerfile with Gitberth's build-args line, secret values go in as BuildKit secrets: the build steps see them,
        // but unlike build args they're never written into the image's history.
        var plainKeys = buildEnv.Where(e => !e.IsSecret).Select(e => e.Key).ToList();
        var secretKeys = buildEnv.Where(e => e.IsSecret).Select(e => e.Key).ToList();
        // A config file a build-time value names by its path (NODE_EXTRA_CA_CERTS=/etc/gitberth/neon-ca.pem) is there while
        // the image builds too, where Gitberth fills in the Dockerfile, or Railpack builds it.
        var files = await BuildFilesAsync(app, buildEnv, log);
        var fileMounts = files.Select((f, i) => new DockerfileMarkers.BuildFileMount(DockerfileMarkers.FileId(i), f.Path, f.Mode)).ToList();
        string dockerfilePath;
        string context;
        // The Dockerfile as written, before Gitberth fills in its marker lines: whether it has them decides how values go in.
        string source;
        // Gitberth filled in its marker lines (a generated or custom Dockerfile; the repo's own is built as it is).
        var filledIn = true;
        int? movedPort = null, detectedPort = null;
        // vercel.json's routing, for an image whose app serves itself: Gitberth's edge applies it on the app's domains.
        string? routesLabel = null;
        // The app's build settings: what its repo doesn't say about how it's built and started, and its routing.
        var settings = Apps.BuildSettings.FromJson(app.BuildSettings);
        if (app.DockerfileMode == DockerfileMode.Custom && !string.IsNullOrWhiteSpace(app.CustomDockerfile))
        {
            log.Step("Using your custom Dockerfile");
            // One started from a generated Dockerfile for a sub-folder app keeps building from the repo root, as it was written to.
            context = app.CustomDockerfile.Contains(DockerfileMarkers.RepoRootContext, StringComparison.Ordinal) ? srcDir : folder;
            source = app.CustomDockerfile;
            var custom = await OwnCachesAsync(await PinnedAsync(DockerfileMarkers.Expand(source, plainKeys, volumeTargets, secretKeys, fileMounts), log, ct), app.Id, ct);
            if (fork) ForkFetches(custom, "the app's custom Dockerfile");
            dockerfilePath = WriteDockerfile(buildDir, context, custom, null, dep.Id, log);
            // One started from a generated nginx site with routing applies it itself.
            if (!app.CustomDockerfile.Contains(NginxRouting.Marker, StringComparison.Ordinal)) routesLabel = RoutesLabel(srcDir, appDir, log, settings.Routing, settings.OutputDirectory);
        }
        else if (app.DockerfileMode == DockerfileMode.Railpack)
        {
            // Always Railpack: Gitberth's analyzer doesn't run, and a Dockerfile of the repo's isn't used.
            if (fork) throw new DeployException(ForkRailpack);
            log.Step(Railpack.RailpackText.Chosen);
            if (HasDockerfile(folder)) log.Line(Railpack.RailpackText.RepoDockerfileUnused);
            return await BuildWithRailpackAsync(db, app, dep, commit, srcDir, appDir, folder, traits, buildEnv, railpackValues, cronLabel, unrecognized: null,
                buildDir, log, ct, RoutesLabel(srcDir, appDir, log, settings.Routing, settings.OutputDirectory), files);
        }
        else
        {
            var detection = analyzer.Analyze(srcDir, new AnalyzeOptions(app.ProjectHint, AppDir: appDir, Build: settings));
            // An upload with nothing in it to build is a folder of files, unless its build settings say how to build it, or the
            // app was something else until now: that's the wrong folder most likely, so the deploy fails and what runs is kept.
            if (app.FromUpload && settings.IsEmpty && app.DetectedKind is null or nameof(ProjectKind.Static)
                && FileFolder.For(detection, srcDir, appDir) is { } loose) detection = loose;
            // Apps from before Gitberth remembered the port detection gave start from what it gave their kind.
            app.DetectedPort ??= DefaultPort(app.DetectedKind);
            // Its build settings name what the repo doesn't have (a Procfile process, a Dockerfile): said as it is.
            if (detection.SettingsProblem is { } problem) throw new DeployException(problem);
            if (detection.Unrecognized)
            {
                // Nothing Gitberth knows: Railpack's turn, without the analyzer's advice to customize the Dockerfile.
                if (fork) throw new DeployException(ForkRailpack);
                log.Step(Railpack.RailpackText.Fallback);
                return await BuildWithRailpackAsync(db, app, dep, commit, srcDir, appDir, folder, traits, buildEnv, railpackValues, cronLabel, detection,
                    buildDir, log, ct, RoutesLabel(srcDir, appDir, log, settings.Routing, settings.OutputDirectory), files);
            }
            if (detection.ContainerPort is int port)
            {
                detectedPort = port;
                if (Follow(app.Ports, app.DetectedPort, app.DetectedKind, port) is { } follow)
                {
                    log.Step($"The app now listens on port {follow.To}, not {follow.Web.ContainerPort}, so its web port moves with it");
                    movedPort = follow.To;
                }
            }
            app.DetectedKind = detection.Kind.ToString();
            app.DetectedSummary = detection.Title;
            app.DetectedFunctions = detection.Functions.Any ? detection.Functions.Label : null;
            foreach (var warning in detection.Warnings) log.Line("warning: " + warning);
            // A site Gitberth serves with nginx has vercel.json's routing in its nginx config; any other app gets it on its domains.
            if (detection.AppliesRouting)
            {
                if (detection.RoutingSummary is { } summary) log.Step(summary);
                foreach (var note in detection.RoutingNotes) log.Line(note);
            }
            else if (detection.Kind != ProjectKind.Unknown)
            {
                routesLabel = RoutesLabel(srcDir, appDir, log, settings.Routing, settings.OutputDirectory);
            }
            context = Inside(srcDir, detection.BuildContext) ?? throw new DeployException($"The build folder '{detection.BuildContext}' isn't inside the repo.");
            switch (detection.Kind)
            {
                case ProjectKind.Unknown:
                    throw new DeployException("Gitberth couldn't work out how to build this project. Add a Dockerfile to the repo, or set a custom Dockerfile in the app's settings.");
                case ProjectKind.Dockerfile:
                    log.Step($"Using the repo's {detection.RepoDockerfile}");
                    dockerfilePath = Inside(srcDir, detection.RepoDockerfile!, mustBeFolder: false)
                        ?? throw new DeployException($"{detection.RepoDockerfile} isn't inside the repo.");
                    source = RepoFiles.ReadBounded(dockerfilePath, RepoFiles.MaxDockerfile)
                        ?? throw new DeployException($"{detection.RepoDockerfile} is too big for a Dockerfile, or a link Gitberth doesn't read through.");
                    if (fork && ForkBuilds.Fetch(source) is { } add) throw new DeployException(ForkBuilds.FetchRefused(detection.RepoDockerfile!, add));
                    filledIn = false;
                    break;
                default:
                    log.Step($"Detected {detection.Title}");
                    if (detection.ListsFiles)
                    {
                        var listed = FolderPages.WriteInto(context);
                        log.Step($"It has no index.html, so {(listed == 1 ? "a page lists its files" : $"{listed.ToString("N0", CultureInfo.InvariantCulture)} pages list its folders and files")}");
                    }
                    // Its api/ functions, and what was left out of them.
                    if (detection.Functions.Any) log.Step(detection.Functions.Summary);
                    foreach (var note in detection.Functions.Notes) log.Line(note);
                    // A sub-folder app built from the root uses Gitberth's ignore file: the repo's root one was written for its own images.
                    var ownIgnore = appDir.Length > 0 && detection.BuildContext.Length == 0;
                    source = detection.Dockerfile!;
                    var made = await OwnCachesAsync(await PinnedAsync(DockerfileMarkers.Expand(source, plainKeys, volumeTargets, secretKeys, fileMounts), log, ct), app.Id, ct);
                    if (fork) ForkFetches(made, "the Dockerfile Gitberth made for it");
                    dockerfilePath = WriteDockerfile(buildDir, context, made, detection.DockerIgnore, dep.Id, log, ownIgnore);
                    break;
            }
            // What came from its build settings, where the repo said nothing; and what the repo decides whatever they say.
            foreach (var used in detection.SettingsUsed.Concat(detection.RepoSays)) log.Line(used);
            // An app in a sub-folder that reaches the rest of the repo (`cd ..`, "file:../server", COPY website/) builds from the root.
            if (appDir.Length > 0 && detection.BuildContext.Length == 0) log.Step($"Building {appDir}/ from the repo root, so it can use the rest of the repo");
        }

        var tag = $"{app.ImageRepository}:{commit.Sha[..7]}";
        dep.ImageTag = tag;
        var can = await BuildsCanAsync(ct);
        var args = Engines.EngineBuilds.Landing(can,
        [
            "build", "--progress=plain", "-f", dockerfilePath, "-t", tag,
            "--label", $"gitberth.app={app.Slug}", "--label", $"gitberth.commit={commit.Sha}",
        ]);
        // Every step runs again, and the base images are pulled: for a build the cache got wrong, or a base image that moved.
        // A base image update's build pulls them too (its cache stays): the new build of a base is what it's for.
        if (dep.NoCache) args.AddRange(["--no-cache", "--pull"]);
        else if (fork || PullsBases(dep)) args.Add("--pull");
        // The port the image's app listens on: its web port.
        if ((movedPort ?? PortRules.WebOf(app.Ports)?.ContainerPort) is int published)
            args.AddRange(["--label", $"{ImageLabels.Port}={published}"]);
        args.AddRange(traits.LabelArgs());
        if (cronLabel is not null) args.AddRange(["--label", $"{ImageLabels.Crons}={cronLabel}"]);
        if (routesLabel is not null) args.AddRange(["--label", $"{ImageLabels.Routes}={routesLabel}"]);
        // Image resizing (vercel.json's images), at the edge or in the site's own nginx: the image says so, and Gitberth's image
        // helpers are kept while a container of it is here.
        var resizes = ImageResizing.ImageResizer.RoutesHaveImages(routesLabel) || filledIn && source.Contains(NginxRouting.ImagesMarker, StringComparison.Ordinal);
        if (resizes) args.AddRange(["--label", $"{ImageLabels.Images}=1"]);
        // A static site's rewrites to other sites (Gitberth's Dockerfile, generated or the app's own in its settings): their
        // upstreams in its nginx, which Gitberth fills with their checked addresses once the container runs.
        if (filledIn && NginxRouting.ProxiesIn(source) is { Count: > 0 } proxies)
            args.AddRange(["--label", $"{ImageLabels.Proxies}={NginxRouting.ProxiesLabel(proxies)}"]);
        // Every cache mount of the build under the app's own scope (BuildKit's namespace for them), the repo's own
        // Dockerfile's too: a cache mount is keyed by its id alone, for every build on the engine, so otherwise one repo's
        // build (a fork's preview) could leave files where another app's build takes them as downloaded packages.
        args.AddRange(["--build-arg", $"BUILDKIT_CACHE_MOUNT_NS={CacheMounts.Scope(await BuildSecrets.KeyAsync(dbFactory, protector, ct), app.Id)}"]);
        // A fork's build runs the official frontend, whatever its # syntax= says.
        if (fork) args.AddRange(ForkBuilds.FrontendArgs);
        // The files go where Gitberth filled in the build-args line; the repo's own Dockerfile is built as it is.
        var mountsFiles = filledIn && DockerfileMarkers.TakesSecrets(source);
        if (files.Count > 0)
            log.Line(mountsFiles ? BuildFilesLine(files)
                : !filledIn ? $"Not there while it builds, as the repo's own Dockerfile is built as it is: {string.Join(", ", files.Select(f => f.Path))}."
                : $"Not there while it builds, as its Dockerfile has no {DockerfileMarkers.BuildArgs} line: {string.Join(", ", files.Select(f => f.Path))}.");
        var values = await BuildValuesAsync(source, filledIn, buildEnv, gitHubKeys, vercelKeys, () => BuildSecrets.KeyAsync(dbFactory, protector, ct),
            mountsFiles ? files.Select((f, i) => (DockerfileMarkers.FileId(i), f.Path, f.Content)).ToList() : null);
        if (values.SetBeforeFrom.Count > 0) log.Line($"Not passed to the build, because the Dockerfile sets them before its first FROM: {string.Join(", ", values.SetBeforeFrom)}");
        args.AddRange(values.Args);
        var processEnv = values.Environment;

        // The digests of the base images the build's output names (BuildKit's FROM …@sha256:… lines).
        var resolved = new Images.BaseImages.Collector();
        if (_buildGate.CurrentCount == 0) log.Step(WaitLine);
        await _buildGate.WaitAsync(ct);
        // The layouts of base images only this host has, for every try of the build below.
        var basesDir = Path.Combine(buildDir, "bases");
        try
        {
            await SetStatusAsync(db, dep, DeployStatus.Building);
            // The commit's image may be here already (the one the app runs, built again): the tag goes back to it unless this takes over.
            await NoteTagAsync(dep, tag);
            log.Step(dep.NoCache ? $"Building {tag} without the build cache: every step runs again, and the base images are pulled" : $"Building {tag}");
            // A build can't join Gitberth's network, so it runs on the host's network with every container on Gitberth's
            // network added by name: the build reaches the same database or API the app uses when it runs. On an engine
            // without BuildKit of its own the build runs in buildx's BuildKit container, which joins Gitberth's network
            // instead, and the network's own DNS answers the names.
            var hosts = fork ? new List<(string Host, string Ip)>() : await _docker.NetworkHostsAsync(CancellationToken.None);
            var reachable = !fork && Engines.EngineBuilds.ReachesContainers(can);
            if (fork) log.Line(ForkBuildLine);
            else if (hosts.Count > 0) log.Line(reachable || await JoinBuilderAsync(log, ct) ? "Reachable by name while building: " + string.Join(", ", hosts.Select(h => h.Host)) : NoReachLine);
            List<string> reach = ["--network", "host", .. hosts.SelectMany(h => new[] { "--add-host", $"{h.Host}:{h.Ip}" })];
            var bases = new List<string>();
            Task<ProcessResult> Build() => _docker.BuildAsync(reachable ? [.. args, .. bases, .. reach, context] : [.. args, .. bases, context],
                new ProcessOptions { Environment = processEnv, OnLine = line => { log.Line(line); resolved.Line(line); }, MaxCapture = 16 * 1024 }, ct);
            var result = fork ? await Build() : await WithLocalBasesAsync(can, basesDir, bases, Build, log, ct);
            // "granting entitlement network.host is not allowed": a Docker host set up to refuse it.
            if (!result.Ok && (result.StdOut + result.StdErr).Contains("entitlement network.host", StringComparison.Ordinal))
            {
                log.Step("This Docker host doesn't let builds use its network, so the build can't reach the other containers. Building without them…");
                reachable = false;
                result = await Build();
            }
            // --pull asks a registry for every base image, and one only this host has (built or loaded here) is in none: it's
            // built again with the host's copy, still without the cache.
            if (!result.Ok && (dep.NoCache || PullsBases(dep)) && !fork && BasePullFailed(result.StdOut + result.StdErr))
            {
                log.Step("A base image is only on this host, not in a registry, so it's built again without pulling the base images…");
                args.Remove("--pull");
                result = await Build();
            }
            if (!result.Ok)
                throw new DeployException(result.ExitCode == -1 ? result.ErrorText : "The image build failed; the log above shows why. The running container wasn't touched.");
        }
        finally
        {
            _buildGate.Release();
            DropLocalBases(basesDir);
        }
        // What it was built from: its Dockerfile's FROM tags (the ARGs before the first FROM as this build was given them).
        await RecordBasesAsync(dep, Images.BaseImages.FromDockerfile(RepoFiles.ReadBounded(dockerfilePath, RepoFiles.MaxDockerfile),
            Images.BaseImages.BuildArgsOf(args, processEnv)), null, resolved, log);
        return new Prepared(tag, movedPort, detectedPort, traits, Images: resizes);
    }

    /// <summary>A base image update's deploy: its build pulls the base images (its cache stays).</summary>
    internal static bool PullsBases(Deployment dep) => dep.Trigger == DeployTrigger.BaseImage;

    /// <summary>
    /// Keeps what a build was made from with its deploy (the app takes it once the deploy works): each tag with the digest the
    /// build's output named, else the one this host's copy of it has; one with neither has no digest, and isn't watched. A
    /// Compose app's service replaces only its own. The log says them, and the tags pinned to a digest.
    /// </summary>
    /// <param name="fromRegistry">The build resolved its bases in their registries (Railpack's BuildKit always does): one its output didn't name is asked there.</param>
    private async Task RecordBasesAsync(Deployment dep, Images.DockerfileBases bases, string? service, Images.BaseImages.Collector resolved, DeployLog log,
        bool fromRegistry = false)
    {
        try
        {
            var digests = new Dictionary<string, string>(resolved.Digests, StringComparer.Ordinal);
            foreach (var tag in bases.Tags.Where(t => !digests.ContainsKey(t)))
            {
                if (fromRegistry && imageService is not null && (await imageService.ResolveAsync(tag, null, CancellationToken.None)).Digest is { } remote) digests[tag] = remote;
                else if (await LocalDigestAsync(tag) is { } digest) digests[tag] = digest;
            }
            var used = Images.BaseImages.Record(bases.Tags, digests, service);
            dep.BaseImages = Images.BaseImages.Write([.. Images.BaseImages.Read(dep.BaseImages).Where(b => b.Service != service), .. used]);
            var whose = service is null ? "" : $" ({service})";
            if (used.Count > 0)
                log.Line($"Base images{whose}: {string.Join(", ", used.Select(b => b.Digest is { } d ? $"{b.Familiar} ({Images.UpdateService.Abbrev(d)})" : b.Familiar))}.");
            if (bases.Pinned.Count > 0)
                log.Line($"Pinned to a digest{whose}, so never rebuilt for a new build of it: {string.Join(", ", bases.Pinned)}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never the deploy's problem: its base images just aren't known until its next build.
            logger.LogWarning(ex, "Couldn't keep the base images of deploy {DeploymentId}", dep.Id);
        }
    }

    // The digest this host's copy of a tag has in its own repository (its RepoDigests); null when there's none.
    private async Task<string?> LocalDigestAsync(string tag)
    {
        if (Images.ImageReference.Parse(tag) is not { } reference) return null;
        var inspect = await _docker.ImageInspectAsync(tag, null, CancellationToken.None);
        if (!inspect.Ok) return null;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(inspect.StdOut) is not System.Text.Json.Nodes.JsonArray { Count: > 0 } images) return null;
            return Images.ImageService.Strings(images[0]?["RepoDigests"])
                .Where(d => Images.ImageReference.Parse(d) is { } named && named.FromImage == reference.FromImage)
                .Select(Images.ImageService.DigestOf).OfType<string>().FirstOrDefault();
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a new commit is left alone (<see cref="BuildFilters"/>): its message asks not to be deployed, its vercel.json
    /// turns off automatic deploys of its branch (git.deploymentEnabled), none of the files it changed since the commit the
    /// app runs is one the app's build filters watch, or the ignored build step says so (exit 0). Null: it's built. When
    /// the filters can't tell (nothing ran yet, the running commit can't be fetched, git can't compare them) or there's no
    /// image to keep running, it's built, and the log says why. Without filters or an ignored build step only the message
    /// and vercel.json are read, and nothing more is fetched.
    /// </summary>
    /// <param name="switches">What the commit's vercel.json says about when it deploys.</param>
    /// <param name="fetch">What was fetched: a Bitbucket fork's preview's fork (From) has the commit that runs; and what the ignored build step gets.</param>
    private async Task<SkipVerdict?> SkipVerdictAsync(AppDefinition app, CommitInfo commit, string srcDir, VercelGit switches, DeployLog log, CancellationToken ct,
        BuildSource fetch)
    {
        var from = fetch.From;
        var asked = BuildFilters.ForMessage(commit.FullMessage);
        var turnedOff = switches.OffBecause(app.Branch) is { } rule
            ? new SkipVerdict(SkipKind.TurnedOff, $"vercel.json turns off automatic deploys of {app.Branch} ({rule} in git.deploymentEnabled)")
            : null;
        var filtered = BuildFilters.Any(app.WatchPaths, app.IgnoredPaths);
        var step = IgnoredBuildStep.CommandFor(switches, Apps.BuildSettings.FromJson(app.BuildSettings));
        if (asked is null && turnedOff is null && !filtered && step is null) return null;
        // A skip keeps the running version: without one, the commit is built whatever it says.
        var why = asked is not null ? $"The commit message says {BuildFilters.MarkerIn(commit.FullMessage)}, but"
            : turnedOff is not null ? $"vercel.json turns off automatic deploys of {app.Branch}, but"
            : filtered ? "The build filters can't skip it:"
            : "The ignored build step isn't run:";
        if (app.CurrentImage is not { } image)
        {
            log.Line($"{why} nothing runs yet, so it's built.");
            return null;
        }
        if (!await _docker.ImageExistsAsync(image, CancellationToken.None))
        {
            log.Line($"{why} the running version's image {image} is gone, so it's built.");
            return null;
        }
        if (asked is not null) return asked;
        if (turnedOff is not null) return turnedOff;
        if (!filtered) return await IgnoreVerdictAsync(app, commit, srcDir, step!.Value, fetch, log, ct);

        // The files that changed since the commit that runs, so changes add up across skipped commits.
        if (app.CurrentCommit is not { } running)
        {
            log.Line("The build filters can't tell what changed: no commit has run yet. Building it.");
            return null;
        }
        IReadOnlyList<string> changed;
        var repo = from ?? RepoRef.Of(app.Owner, app.Repo);
        if (repo is GitLabRepoRef project && gitLab is not null)
        {
            // A GitLab project: its compare says which files changed, without fetching the running commit.
            try
            {
                var compared = string.Equals(running, commit.Sha, StringComparison.OrdinalIgnoreCase)
                    ? new GitLabCompare([], TimedOut: false)
                    : await gitLab.CompareAsync(project, running, commit.Sha, ct);
                if (compared.TimedOut)
                {
                    log.Line($"The build filters can't tell what changed since {Short(running)}, the commit that runs: GitLab's compare timed out on that many changes. Building it.");
                    return null;
                }
                changed = compared.Paths;
            }
            catch (GitLabApiException ex)
            {
                log.Line($"The build filters can't tell what changed since {Short(running)}, the commit that runs ({ex.Message.TrimEnd('.')}). Building it.");
                return null;
            }
        }
        else
        {
            try
            {
                if (!string.Equals(running, commit.Sha, StringComparison.OrdinalIgnoreCase)) await git.FetchCommitAsync(repo, running, srcDir, ct);
                changed = await git.ChangedFilesAsync(srcDir, running, ct);
            }
            catch (GitException ex)
            {
                log.Line($"The build filters can't tell what changed since {Short(running)}, the commit that runs ({ex.Message.TrimEnd('.')}). Building it.");
                return null;
            }
        }
        if (BuildFilters.Relevant(changed, app.WatchPaths, app.IgnoredPaths) is { } watched)
        {
            var more = changed.Count - 1;
            log.Line($"The build filters let it through: {watched} changed since {Short(running)}{(more > 0 ? $", with {more} more file{(more == 1 ? "" : "s")}" : "")}.");
            // The ignored build step has the last word, as Vercel's.
            return step is { } then ? await IgnoreVerdictAsync(app, commit, srcDir, then, fetch, log, ct) : null;
        }
        return BuildFilters.ForChanges(changed, app.WatchPaths, app.IgnoredPaths);
    }

    /// <summary>
    /// The ignored build step's verdict on a commit (<see cref="IgnoredBuildStep"/>): its history fetched first (the
    /// commit's last commits, and the commit the app runs), then the command run in its throwaway container. Exit 0 skips
    /// it; any other exit, a run past the time limit or one that can't run builds it, and the log says which.
    /// </summary>
    private async Task<SkipVerdict?> IgnoreVerdictAsync(AppDefinition app, CommitInfo commit, string srcDir, (string Command, bool FromRepo) step, BuildSource fetch,
        DeployLog log, CancellationToken ct)
    {
        // As the log shows it: one line, with a secret it carries hidden (a Read token reads the log).
        var shown = Security.Masking.Text(string.Concat(step.Command.Select(c => char.IsControl(c) ? ' ' : c)));
        log.Step($"Running the ignored build step{(step.FromRepo ? " from vercel.json" : "")}: {shown}");
        var repo = fetch.From ?? RepoRef.Of(app.Owner, app.Repo);
        var running = app.CurrentCommit is { } current && !string.Equals(current, commit.Sha, StringComparison.OrdinalIgnoreCase) ? current : null;
        try
        {
            // The commit's last commits, as Vercel's clone has them (git diff HEAD^ HEAD), and the commit that runs (VERCEL_GIT_PREVIOUS_SHA).
            await git.FetchCommitAsync(repo, commit.Sha, srcDir, ct, IgnoredBuildStep.Depth);
            if (running is not null) await git.FetchCommitAsync(repo, running, srcDir, ct);
        }
        catch (GitException ex)
        {
            log.Line($"warning: its history couldn't all be fetched ({ex.Message.TrimEnd('.')}), so a git command in it may not find the commits it asks for.");
        }
        var context = fetch.Asking;
        var vercel = context?.Vercel ?? new VercelContext(null, Production: app.ParentAppId is null, Preview: app.ParentAppId is not null);
        var env = IgnoredBuildStep.Env(vercel.Facts(app, commit.Sha, commit.Subject, commit.Author, AppTraits.None), app.CurrentCommit, context?.Env ?? []);
        log.Mask(env.Where(e => e.IsSecret).Select(e => e.Value));
        var result = await IgnoreStep.RunAsync(step.Command, srcDir, app.Subdirectory?.Trim().Trim('/') ?? "", env, log.Line, ct);
        if (result.Why is { } why)
        {
            log.Line($"The ignored build step didn't decide: {why}. Building it.");
            return null;
        }
        if (result.Skip) return new SkipVerdict(SkipKind.Ignored, IgnoredBuildStep.SkipReason);
        log.Line($"The ignored build step said to build it (exit {result.ExitCode}).");
        return null;
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    /// <summary>
    /// Whether a build failed because BuildKit couldn't find a base image in its registry ("failed to resolve source
    /// metadata for docker.io/library/base:1: pull access denied…" or "…: not found"), as --pull makes it look for one only
    /// this host has.
    /// </summary>
    internal static bool BasePullFailed(string output) =>
        output.Contains("failed to resolve source metadata", StringComparison.OrdinalIgnoreCase)
        && (output.Contains("pull access denied", StringComparison.OrdinalIgnoreCase) || output.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || output.Contains("repository does not exist", StringComparison.OrdinalIgnoreCase));

    /// <summary>What hands a build its values: docker build's arguments, and the environment the docker CLI reads values from.</summary>
    /// <param name="SetBeforeFrom">The repo's GitHub values left out because the Dockerfile sets them before its first FROM.</param>
    internal sealed record BuildValues(List<string> Args, Dictionary<string, string> Environment, IReadOnlyList<string> SetBeforeFrom);

    /// <summary>
    /// The build's values as docker build takes them. Plain ones go in as build args, their values through the CLI's
    /// environment where they can. In a Dockerfile with Gitberth's build-args line, secret ones go in as BuildKit secrets,
    /// which are never written into the image's history; and where Gitberth filled that line in, the steps that see them
    /// are keyed to their values by <see cref="DockerfileMarkers.SecretsArg"/> (<see cref="BuildSecrets"/>), because
    /// BuildKit leaves secrets out of its cache.
    /// </summary>
    /// <param name="source">The Dockerfile as written, before Gitberth fills in its marker lines: whether it has them decides how values go in.</param>
    /// <param name="filledIn">Gitberth filled in its marker lines (a generated or custom Dockerfile); the repo's own is built as it is.</param>
    /// <param name="gitHubKeys">Which of <paramref name="buildEnv"/> come from the repo's GitHub variables.</param>
    /// <param name="vercelKeys">Which of <paramref name="buildEnv"/> are Vercel's.</param>
    /// <param name="key">This installation's key for the secrets' stamp, asked for only when secrets are mounted.</param>
    /// <param name="files">
    /// The files its steps get at their paths (<see cref="DockerfileMarkers.BuildFileMount"/>), each from a BuildKit secret of
    /// its ID: only where Gitberth filled in the build-args line, which mounts them. They key the steps' cache as secrets do.
    /// </param>
    internal static async Task<BuildValues> BuildValuesAsync(string source, bool filledIn, IReadOnlyList<EnvValue> buildEnv, IReadOnlySet<string> gitHubKeys,
        IReadOnlySet<string> vercelKeys, Func<Task<byte[]>> key, IReadOnlyList<(string Id, string Path, string Content)>? files = null)
    {
        var args = new List<string>();
        var processEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        var asSecrets = DockerfileMarkers.TakesSecrets(source);
        // A hand-written Dockerfile's ARGs before its first FROM pick base images and tool versions; a GitHub variable
        // shared by the whole repo (NODE_VERSION, say) shouldn't change them. The app's own build-time values still do.
        IReadOnlySet<string> globalArgs = asSecrets ? new HashSet<string>() : DockerfileMarkers.GlobalArgs(source);
        var setBeforeFrom = buildEnv.Where(e => gitHubKeys.Contains(e.Key) && globalArgs.Contains(e.Key)).Select(e => e.Key).ToList();
        // Without Gitberth's build-args line a Dockerfile only takes the ARGs it declares, and Docker warns about the rest.
        var declared = asSecrets ? null : DeclaredArgs(source);
        var skipped = setBeforeFrom.Concat(buildEnv.Where(e => declared is not null && vercelKeys.Contains(e.Key) && !declared.Contains(e.Key)).Select(e => e.Key)).ToList();
        var mounted = new List<EnvValue>();
        foreach (var e in buildEnv.Where(e => !skipped.Contains(e.Key)))
        {
            if (asSecrets && e.IsSecret)
            {
                // The docker CLI reads it from a neutral name, so no variable it uses itself can be shadowed.
                var name = $"GITBERTH_SECRET_{mounted.Count}";
                args.AddRange(["--secret", $"id={e.Key},env={name}"]);
                processEnv[name] = e.Value;
                mounted.Add(e);
                continue;
            }
            args.Add("--build-arg");
            if (EnvPassing.CanPassViaEnvironment(e.Key))
            {
                args.Add(e.Key);
                processEnv[e.Key] = e.Value;
            }
            else
            {
                args.Add($"{e.Key}={e.Value}");
            }
        }
        foreach (var (id, path, content) in files ?? [])
        {
            var name = $"GITBERTH_SECRET_{mounted.Count}";
            args.AddRange(["--secret", $"id={id},env={name}"]);
            processEnv[name] = content;
            mounted.Add(new EnvValue($"{id}:{path}", content, IsSecret: true));
        }
        // BuildKit keeps secret values out of its cache, so the steps that see them are keyed to them by a build arg that
        // gives nothing away (BuildSecrets): a changed value (or file), or another scope's, builds them again.
        if (filledIn && mounted.Count > 0)
            args.AddRange(["--build-arg", $"{DockerfileMarkers.SecretsArg}={BuildSecrets.Stamp(await key(), mounted)}"]);
        return new BuildValues(args, processEnv, setBeforeFrom);
    }

    /// <summary>
    /// The app's config files that a build-time value names by their path (NODE_EXTRA_CA_CERTS=/etc/gitberth/neon-ca.pem,
    /// <see cref="Workbench.ConfigFiles.ForBuildAsync"/>), which its build gets there too: not a secret one, which the build's steps
    /// would hold, nor one at a path a build can't mount a file at. The log says which is left out, and why.
    /// </summary>
    private async Task<IReadOnlyList<Workbench.BuildConfigFile>> BuildFilesAsync(AppDefinition app, IReadOnlyList<EnvValue> buildEnv, DeployLog log)
    {
        if (configFiles is null || buildEnv.Count == 0) return [];
        var named = await configFiles.ForBuildAsync(app, buildEnv.Select(e => e.Value), CancellationToken.None);
        var files = new List<Workbench.BuildConfigFile>();
        foreach (var f in named)
        {
            var by = string.Join(", ", buildEnv.Where(e => e.Value.Trim() == f.Path).Select(e => e.Key).Distinct());
            if (f.Secret) log.Line($"Not there while it builds, as it's a secret config file: {f.Path} ({by} names it).");
            else if (!DockerfileMarkers.Mountable(f.Path)) log.Line($"Not there while it builds, as a build can't put a file at a path with those characters: {f.Path} ({by} names it).");
            else files.Add(f);
        }
        return files;
    }

    /// <summary>"There while it builds too, as build-time values name them: /etc/gitberth/neon-ca.pem."</summary>
    internal static string BuildFilesLine(IReadOnlyList<Workbench.BuildConfigFile> files) =>
        $"There while it builds too, as build-time values name {(files.Count == 1 ? "it" : "them")}: {string.Join(", ", files.Select(f => f.Path))}.";

    /// <summary>Every ARG a Dockerfile declares, in any stage.</summary>
    internal static HashSet<string> DeclaredArgs(string dockerfile) =>
        dockerfile.Replace("\r\n", "\n").Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("ARG ", StringComparison.OrdinalIgnoreCase))
            .SelectMany(line => line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split('=')[0]))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>A path inside the clone, or null when it leaves the clone or doesn't exist.</summary>
    private static string? Inside(string srcDir, string relative, bool mustBeFolder = true)
    {
        var full = Path.GetFullPath(Path.Combine(srcDir, relative.Replace('/', Path.DirectorySeparatorChar)));
        var root = Path.GetFullPath(srcDir);
        if (full != root && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return (mustBeFolder ? Directory.Exists(full) : File.Exists(full)) ? full : null;
    }

    /// <param name="preferOwnIgnore">Use Gitberth's ignore file even when the context has its own .dockerignore.</param>
    /// <summary>What a fork's preview build says instead of the names it reaches: it reaches none.</summary>
    internal const string ForkBuildLine =
        "A pull request from a fork builds on its own: from registries' images only (pulled), without the host's network or Gitberth's containers.";

    /// <summary>Why a fork's preview isn't built with Railpack.</summary>
    internal const string ForkRailpack = "A pull request from a fork isn't built with Railpack, whose builds run where Gitberth's containers are reachable: "
        + "add a Dockerfile to it, or build the app with one (its Build and start settings).";

    /// <summary>
    /// A fork's build fetches nothing from the network (<see cref="ForkBuilds.Fetch"/>), in the Dockerfile as it's built:
    /// Gitberth's own from the repo's files, or the app's custom one, after its build args, volumes and cache mounts went in.
    /// A value of the repo's that reached a line of it can't slip an ADD past the check (the security review of phase A).
    /// </summary>
    /// <exception cref="DeployException">It has an ADD from the network.</exception>
    private static void ForkFetches(string dockerfile, string what)
    {
        if (ForkBuilds.Fetch(dockerfile) is { } add) throw new DeployException(ForkBuilds.FetchRefused(what, add));
    }

    // A Dockerfile Gitberth writes (a generated one, the app's custom one) with cache mounts of the app's own (CacheMounts).
    private async Task<string> OwnCachesAsync(string dockerfile, int appId, CancellationToken ct) =>
        CacheMounts.Apply(dockerfile, CacheMounts.IdPrefix(await BuildSecrets.KeyAsync(dbFactory, protector, ct), appId));

    private string WriteDockerfile(string buildDir, string context, string content, string? dockerIgnore, int deploymentId, DeployLog log, bool preferOwnIgnore = false)
    {
        // The Dockerfile lives outside the clone, so the repo is never modified. BuildKit reads Dockerfile.dockerignore,
        // next to it, in place of the context's .dockerignore.
        var path = Path.Combine(buildDir, "Dockerfile");
        File.WriteAllText(path, content);
        if (dockerIgnore is not null && (preferOwnIgnore || !File.Exists(Path.Combine(context, ".dockerignore"))))
            File.WriteAllText(path + ".dockerignore", dockerIgnore);
        File.WriteAllText(DeployPaths.DockerfileCopy(options, deploymentId), content);
        foreach (var line in DockerfileTemplates.ForLog(content)) log.Line("  | " + line);
        return path;
    }

    /// <param name="OldKeptRunning">The new version failed next to the old one, which never stopped.</param>
    /// <param name="Cancelled">Cancelled while the new version was checked next to the old one, which never stopped.</param>
    /// <param name="Networks">The app's own networks as they were saved when the swap read them, under its lock: one that's gone included.</param>
    /// <param name="ListensOn">A Railpack image's app didn't open its web port but listens on this one: the web port moves there (plan D4).</param>
    /// <param name="CancelledHow">What a cancel left, when the running container was touched (a server's release command runs after it stopped): said in place of "The running container wasn't touched."</param>
    /// <param name="Suspended">Gitberth is stopping during the deploy's rolling release: both versions and the split stay, and it goes on once Gitberth is back.</param>
    /// <param name="RolloutBack">A rolling release was rolled back (by hand, by itself, or its new version stopped): <see cref="Error"/> says why, with the counts.</param>
    private sealed record SwapOutcome(bool Ok, bool RolledBack, string? Error, bool OldKeptRunning = false, bool Cancelled = false,
        IReadOnlyList<AppNetwork>? Networks = null, int? ListensOn = null, string? CancelledHow = null, bool Suspended = false, bool RolloutBack = false);

    /// <summary>What every container one swap starts is created with besides the app's own settings.</summary>
    /// <param name="Networks">The app's own networks, read under its lock.</param>
    /// <param name="NetworkIds">The IDs docker run is given for networks whose names have capitals, by name (see <see cref="NetworkJoin.Id"/>).</param>
    /// <param name="GatewayPriority">The engine takes gateway priorities (API 1.48, Docker 28).</param>
    /// <param name="LanIpv4Only">The host has an IPv6 address the internet can reach, so the LAN's ports go on IPv4 only.</param>
    /// <param name="Deploy">This deploy, recorded on the containers it starts.</param>
    /// <param name="Railpack">The image is Railpack's: a Command runs through its bash -c, and the container has to open its web port.</param>
    /// <param name="MayMove">The web port may move to the one other port the app listens on (once a deploy).</param>
    /// <param name="ConfigMounts">The app's config files (B3), each mounted read-only at its path.</param>
    /// <param name="Rollout">The rolling release the swap runs once the new version passed its checks (<see cref="RollOutAsync"/>); null for none.</param>
    private sealed record SwapContext(IReadOnlyList<string> LogOptions, IReadOnlyList<AppNetwork> Networks, IReadOnlyDictionary<string, string> NetworkIds,
        bool GatewayPriority, bool LanIpv4Only, (int Id, DeployTrigger Trigger) Deploy, bool Railpack = false, bool MayMove = false,
        IReadOnlyList<VolumeMount>? ConfigMounts = null, RollingRelease? Rollout = null);

    private ContainerSpec Spec(AppDefinition app, string image, List<EnvValue> env, IReadOnlyList<PortMapping> ports, SwapContext with,
        string? name = null, string? restartPolicy = null, bool bridge = false) =>
        ContainerSpecFactory.For(app, image, env, options.Network, with.LogOptions, ports, name, restartPolicy, bridge, with.Deploy,
            with.Networks, with.GatewayPriority, with.LanIpv4Only, with.NetworkIds, railpackImage: with.Railpack, configMounts: with.ConfigMounts);

    /// <param name="ports">What to publish. The app's saved ports only change once the swap has worked.</param>
    /// <param name="deploy">This deploy, recorded on the containers it starts.</param>
    /// <param name="railpack">The image is Railpack's (<see cref="SwapContext.Railpack"/>).</param>
    /// <param name="mayMove">The web port may move to the one other port a Railpack image's app listens on.</param>
    /// <param name="resume">The deploy's rolling release goes on where it was when Gitberth stopped (<see cref="DeployRequest.Resume"/>).</param>
    /// <param name="toFill">New volumes that get what the old version keeps at their folders (<see cref="ReadyVolumesAsync"/>).</param>
    /// <param name="releases">The deploy has a release command, which runs here when <paramref name="toFill"/> has any: after its files are there.</param>
    private async Task<SwapOutcome> SwapAsync(AppDefinition app, string image, List<EnvValue> env, IReadOnlyList<PortMapping> ports,
        (int Id, DeployTrigger Trigger) deploy, DeployLog log, CancellationToken ct, bool railpack = false, bool mayMove = false, bool resume = false,
        IReadOnlyList<VolumeAt>? toFill = null, bool releases = false)
    {
        // Not cancellable once started: a half-finished swap is worse than a finished one.
        using var _ = await locks.AcquireAsync(app.Id, CancellationToken.None);
        // Stopped since this deploy was queued (a scheduled restart's, then the owner's Stop): it isn't started again.
        await using (var fresh = await dbFactory.CreateDbContextAsync(CancellationToken.None))
            if (await fresh.Apps.AsNoTracking().Where(a => a.Id == app.Id).Select(a => (DesiredState?)a.DesiredState).FirstOrDefaultAsync() == DesiredState.Stopped)
            {
                log.Step("The app was stopped while this deploy waited, so it isn't started again.");
                // A rolling release it would have gone on with ends: its new version goes, and the edge stops splitting.
                if (resume && await ResumedRolloutAsync(deploy.Id) is { } left)
                {
                    var ended = left with { Ended = RolloutEnd.Cancelled, EndedAt = DateTime.UtcNow, Why = "Cancelled: the app was stopped" };
                    _rolledOut[deploy.Id] = ended;
                    await SaveRolloutAsync(deploy.Id, ended);
                    await _docker.RemoveAsync(left.Candidate);
                    await SplitAsync(app, log);
                }
                return new SwapOutcome(false, false, "Cancelled: the app was stopped.", Cancelled: true);
            }
        var name = app.ContainerName;
        var previous = name + PreviousSuffix;
        try
        {
            await _docker.EnsureNetworkAsync();
        }
        catch (InvalidOperationException ex)
        {
            return new SwapOutcome(false, false, ex.Message);
        }

        // A rolling release Gitberth stopped in the middle of: its new version still runs next to the old one, and it goes on.
        var resumed = resume ? await ResumedRolloutAsync(deploy.Id) : null;
        if (resumed is not null)
        {
            var (gp, lan) = await HostTraitsAsync();
            var (kept, on, keptIds) = await NetworksAsync(app, log);
            var again = new SwapContext(await _docker.GetLogOptionsAsync(), on, keptIds, gp, lan, deploy, railpack, mayMove, await ConfigMountsAsync(app, log));
            if (await _docker.InspectStateAsync(resumed.Candidate) is not { Running: true } || await _docker.InspectStateAsync(name) is not { Running: true })
                return await ResumedGoneAsync(app, deploy.Id, resumed, log);
            // Everyone went to the new version, but the domains couldn't be moved to it: the running version stays (no usual swap here).
            return (await SwapWithBridgeAsync(app, image, env, ports, again, log, ct, resumed)
                ?? new SwapOutcome(false, true, "The app's domains couldn't be sent to the new version, so the running version stays.", OldKeptRunning: true)) with { Networks = kept };
        }
        // A temporary container an interrupted deploy left behind goes first, once visitors are off it.
        await TidyBridgeAsync(app, log);
        if (await _docker.ContainerExistsAsync(previous)) await _docker.RemoveAsync(previous);
        var hadOld = await _docker.ContainerExistsAsync(name);
        var (gatewayPriority, lanIpv4Only) = await HostTraitsAsync();
        // Read under the app's lock, which joining a network takes too: a network joined while the image built isn't lost.
        var (saved, there, ids) = await NetworksAsync(app, log);
        var with = new SwapContext(await _docker.GetLogOptionsAsync(), there, ids, gatewayPriority, lanIpv4Only, deploy, railpack, mayMove,
            await ConfigMountsAsync(app, log));
        if (hadOld)
        {
            var bridge = await CanBridgeAsync(app, ports);
            if (bridge.Why is { } why) log.Line($"The swap takes a few seconds of downtime: {why}.");
            // A rolling release: the new version gets a share of the visitors before everyone, when the app can have one.
            with = with with { Rollout = await RolloutForAsync(app, deploy.Trigger, bridge, log) };
            if (bridge.Ok && await SwapWithBridgeAsync(app, image, env, ports, with, log, ct) is { } bridged) return bridged with { Networks = saved };
        }

        // Visitors of the app's domains get the down page while the container is replaced, rather than Cloudflare's error:
        // it's routed, and cloudflared runs it, before the old container stops, and they go back once the new version
        // passed its checks, or the old one is back.
        var downPage = hadOld && await ShowDownPageAsync(app, log);
        try
        {
            if (hadOld)
            {
                log.Step("Stopping the current container");
                await _docker.StopAsync(name);
                var moved = await _docker.RenameAsync(name, previous);
                if (!moved.Ok)
                {
                    await _docker.StartAsync(name);
                    return new SwapOutcome(false, false, "Couldn't move the old container aside: " + moved.ErrorText);
                }
            }

            // What the old version kept in itself, where there's a volume now; then its release command, which had to wait for it.
            var filled = new List<VolumeAt>();
            var failure = hadOld && toFill is { Count: > 0 } ? await CarryAsync(app, previous, image, toFill, filled, log) : null;
            if (failure is null && releases && toFill is { Count: > 0 })
            {
                try
                {
                    await ReleaseAsync(app, image, env, railpack, log, ct);
                }
                catch (DeployException ex)
                {
                    failure = ex.Message;
                }
            }

            var spec = Spec(app, image, env, ports, with);
            if (failure is null)
            {
                log.Step("Starting the new container");
                log.Line(spec.ToDisplayString());
                var (args, processEnv) = spec.BuildRunCommand();
                var run = await _docker.RunContainerAsync(args, new ProcessOptions { Environment = processEnv });
                failure = run.Ok ? null : "docker run failed: " + run.ErrorText;
            }
            failure ??= await VerifyAsync(app, spec, log, ct);
            // A Railpack image's app is told PORT, but nothing makes it listen there: visitors only go to a port it opened.
            int? listensOn = null;
            if (failure is null && with.Railpack) (failure, listensOn) = await RailpackListensAsync(name, spec.Ports, spec.Ports, with.MayMove, log);
            if (failure is null)
            {
                if (hadOld) await _docker.RemoveAsync(previous);
                return new SwapOutcome(true, false, null, Networks: saved);
            }

            await ShowLastOutputAsync(name, log);
            await _docker.RemoveAsync(name);
            await EmptyAgainAsync(filled, log);
            if (!hadOld) return new SwapOutcome(false, false, failure, ListensOn: listensOn);

            var restored = await _docker.RenameAsync(previous, name);
            if (restored.Ok) restored = await _docker.StartAsync(name);
            return restored.Ok
                ? new SwapOutcome(false, true, failure, ListensOn: listensOn)
                : new SwapOutcome(false, false, $"{failure} Restoring the previous container also failed: {restored.ErrorText}");
        }
        finally
        {
            if (downPage) await HideDownPageAsync(app, log);
        }
    }

    /// <summary>
    /// Before a swap stops the running container: the app's domains go to the down page (its down page on, domains on with
    /// a token, and the app has a domain), and the deploy waits until cloudflared runs that. True when the down page was
    /// asked for, so <see cref="HideDownPageAsync"/> has to send them back; a sync that failed is only logged.
    /// </summary>
    private async Task<bool> ShowDownPageAsync(AppDefinition app, DeployLog log)
    {
        if (downStates is null || !app.DownPage) return false;
        var begun = false;
        try
        {
            if (!await domains.EnabledAsync() || !await domains.TokenSavedAsync()) return false;
            var hostnames = await domains.HostnamesAsync(app.Id);
            if (hostnames.Count == 0) return false;
            log.Step($"Sending {string.Join(", ", hostnames)} to the down page while the container is replaced");
            downStates.BeginUpdate(app.Id);
            begun = true;
            var since = DateTime.UtcNow;
            var report = await domains.SyncAsync(CancellationToken.None);
            foreach (var note in report.Notes.Where(n => n.Problem && (n.Hostname is null || hostnames.Contains(n.Hostname)))) log.Line("warning: " + note.Text);
            await WaitForTunnelAsync(report.TunnelVersion is long version ? new TunnelChange(version, since) : null, log);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Sending the domains of {App} to the down page failed", app.Slug);
            log.Line("warning: the app's domains couldn't be sent to the down page: " + ex.Message);
        }
        return begun;
    }

    /// <summary>
    /// After the swap, whichever way it went: the app's domains go back to it, once cloudflared runs that. When no container
    /// of it runs now (the restore failed too), they stay on the down page as for any app whose container is down.
    /// </summary>
    /// <param name="running">Whether the app's container runs now, when the swap knows (a server's); else Docker is asked.</param>
    private async Task HideDownPageAsync(AppDefinition app, DeployLog log, bool? running = null)
    {
        try
        {
            if (!(running ?? await _docker.InspectStateAsync(app.ContainerName) is { Running: true })) downStates!.Set(app.Id, DownReason.NotRunning);
            downStates!.EndUpdate(app.Id);
            var since = DateTime.UtcNow;
            var report = await domains.SyncAsync(CancellationToken.None);
            var hostnames = await domains.HostnamesAsync(app.Id);
            foreach (var note in report.Notes.Where(n => n.Problem && (n.Hostname is null || hostnames.Contains(n.Hostname)))) log.Line("warning: " + note.Text);
            if (report.TunnelVersion is long version)
            {
                log.Step("Sending visitors back to the app");
                await WaitForTunnelAsync(new TunnelChange(version, since), log);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Sending the domains of {App} back from the down page failed", app.Slug);
            log.Line("warning: the app's domains couldn't be sent back from the down page yet: " + ex.Message);
        }
    }

    // Only when the container exists; if docker run failed before creating it there's nothing to show.
    private async Task ShowLastOutputAsync(string container, DeployLog log)
    {
        var tail = await _docker.LogsTailAsync(container, 60);
        var output = (tail.StdOut + tail.StdErr).TrimEnd();
        if (!tail.Ok || output.Length == 0) return;
        log.Step("Last output from the new container:");
        foreach (var line in output.Split('\n')) log.Line("  " + line);
    }

    /// <summary>
    /// Whether a deploy can start the new version next to the running one, with the domains' visitors kept on whichever is
    /// up (<see cref="SwapWithBridgeAsync"/>): the app has a domain, on a tunnel that reaches apps by their host port, a web
    /// port on the host that keeps its container port, no volume (two copies writing the same files at once isn't safe),
    /// and a spare port is free. It changes nothing, so anything that says domain visitors aren't affected asks it first.
    /// </summary>
    /// <param name="ports">What the deploy publishes; the app's saved ports when null. The tunnel follows the saved ones.</param>
    public async Task<BridgeCheck> CanBridgeAsync(AppDefinition app, IReadOnlyList<PortMapping>? ports = null, CancellationToken ct = default)
    {
        if (!await domains.EnabledAsync(ct) || !await domains.TokenSavedAsync(ct) || (await domains.HostnamesAsync(app.Id, ct)).Count == 0) return BridgeCheck.Unseen;
        if (await _docker.InspectStateAsync(app.ContainerName, ct) is not { Running: true }) return BridgeCheck.Unseen;
        // docker compose up replaces a Compose app's services in place: its domains get the down page meanwhile.
        if (app.IsCompose) return new BridgeCheck(false, "docker compose replaces its services in place");
        var main = PortRules.WebOf(ports ?? app.Ports);
        var saved = PortRules.WebOf(app.Ports);
        // The same rules as the Ports card's "domain visitors aren't affected", then what only a deploy can find out.
        var tunnelOnHost = (await domains.FindTunnelAsync(ct)).Tunnel is { HostNetwork: true };
        var why = BridgeRules.WhyNot(new BridgeFacts(DomainsOn: true, HasDomain: true, Running: true, app.Volumes.Count > 0, main is not null, tunnelOnHost, main?.Access == PortAccess.Internal))
            // The tunnel follows the port the app's saved settings name, which only changes once this deploy has worked.
            ?? (main!.ContainerPort != saved?.ContainerPort ? $"the web port moves to port {main.ContainerPort} with this deploy"
                : await _docker.ContainerExistsAsync(app.ContainerName + BridgeSuffix, ct) ? "the temporary container of an earlier deploy couldn't be removed yet"
                : await SpareAsync(await domains.TunnelHostPortsAsync(ct), ct) is null ? "no host port is free for the new version to start on first"
                : null);
        return new BridgeCheck(why is null, why);
    }

    /// <summary>
    /// A free port on 127.0.0.1 for the new version to start on next to the old one, from the start of the spare ports up;
    /// null when there's none, or Docker can't say which are free. Without the host-port map (in tests) none is taken.
    /// </summary>
    /// <param name="routed">Ports the tunnel's rules go to: the new version mustn't get anyone else's visitors.</param>
    private async Task<int?> SpareAsync(IEnumerable<int> routed, CancellationToken ct = default)
    {
        if (hostPorts is null) return HostPortMap.Spare([], HostScan.DefaultRandomRange, 8100, routed);
        try
        {
            return await hostPorts.SpareAsync(routed, ct);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or System.Text.Json.JsonException)
        {
            logger.LogWarning(ex, "Docker didn't say which host ports are free, so a new version can't start next to the old one");
            return null;
        }
    }

    /// <summary>
    /// What the engine and the host decide for every container a deploy starts: whether networks can be joined at a lower
    /// gateway priority (API 1.48, Docker 28), and whether the LAN's ports go on IPv4 only, because the host has an IPv6
    /// address the internet can reach (or its network couldn't be read, so it may have) and the LAN is this network, not
    /// the internet. From the host's last scan: only the first after Gitberth starts is waited for.
    /// </summary>
    private async Task<(bool GatewayPriority, bool LanIpv4Only)> HostTraitsAsync()
    {
        var api = await _docker.ServerApiVersionAsync(CancellationToken.None);
        var scan = hostScanner is null ? null : await hostScanner.LatestAsync(CancellationToken.None);
        return (api is not null && api >= DockerCli.GwPriorityApi, scan?.LanIpv4Only == true);
    }

    /// <summary>
    /// The app's own networks as they're saved now, and the ones of them that are there: one that isn't any more (removed
    /// outside Gitberth) is left out, with a warning, rather than failing the deploy. A network whose name has capitals,
    /// the shared one included, goes to docker run by its ID (see <see cref="NetworkJoin.Id"/>).
    /// </summary>
    private async Task<(List<AppNetwork> Saved, List<AppNetwork> There, Dictionary<string, string> Ids)> NetworksAsync(AppDefinition app, DeployLog log)
    {
        List<AppNetwork> rows;
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
            rows = await db.AppNetworks.AsNoTracking().Where(n => n.AppId == app.Id).OrderBy(n => n.Id).ToListAsync(CancellationToken.None);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        if (HasCapitals(options.Network) && await NetworkIdAsync(options.Network) is { } shared) ids[options.Network] = shared;
        var there = new List<AppNetwork>();
        foreach (var row in rows)
        {
            if (row.Network == options.Network)
            {
                there.Add(row);
            }
            else if (await NetworkIdAsync(row.Network) is { } id)
            {
                there.Add(row);
                if (HasCapitals(row.Network)) ids[row.Network] = id;
            }
            else
            {
                log.Line($"warning: the network {row.Network} isn't there any more, so the new container isn't on it.");
            }
        }
        return (rows, there, ids);
    }

    // A network's ID, by its exact name; null when there's no such network.
    private async Task<string?> NetworkIdAsync(string network) =>
        await _docker.NetworkInspectAsync(network, "{{.Id}}") is { Ok: true } found && found.StdOut.Trim() is { Length: > 0 } id ? id : null;

    // docker run lower-cases what --network's name= says, so only a name without capitals can be given to it as it is.
    private static bool HasCapitals(string network) => network.Any(char.IsUpper);

    /// <summary>
    /// A swap that visitors on the app's domains don't notice:
    /// <list type="number">
    /// <item>the new version starts next to the old one, on a spare port, and has to pass the same checks and open its port;</item>
    /// <item>the tunnel sends the app's domains to it, and Gitberth waits until cloudflared runs that;</item>
    /// <item>the old container stops, and the new version starts again on the app's own port and is checked again;</item>
    /// <item>the domains go back to that port once it answers, and the temporary container goes.</item>
    /// </list>
    /// The old container serves until step 3, so a new version that fails step 1 never interrupts anything. Null when the
    /// new version couldn't be started on the side, or the tunnel couldn't be moved: then the usual swap runs. An own LAN
    /// address stays with the old container until step 3: the temporary one isn't on gitberth-lan (two containers can't
    /// hold one address), and Docker lets go of a stopped container's address, so the new one takes it when it starts, as
    /// in the usual swap and a rollback (checked on CT 101).
    /// </summary>
    /// <param name="resumed">
    /// A rolling release Gitberth stopped in the middle of: its new version runs already, having passed its checks, so the
    /// release goes on where it was (<see cref="RollOutAsync"/>), and the swap after it as usual.
    /// </param>
    private async Task<SwapOutcome?> SwapWithBridgeAsync(AppDefinition app, string image, List<EnvValue> env, IReadOnlyList<PortMapping> ports,
        SwapContext with, DeployLog log, CancellationToken ct, RolloutState? resumed = null)
    {
        var name = app.ContainerName;
        var bridge = name + BridgeSuffix;
        var previous = name + PreviousSuffix;
        if (PortRules.WebOf(ports) is not { } main) return null;
        string? failure;
        if (resumed is null)
        {
            var (started, side) = await StartBridgeAsync(app, image, env, ports, with, log, main, bridge);
            if (!started) return null;
            failure = await VerifyAsync(app, side!, log, ct);
            int? listensOn = null;
            if (failure is null)
                (failure, listensOn) = with.Railpack ? await RailpackListensAsync(bridge, side!.Ports, ports, with.MayMove, log) : (await ListeningAsync(bridge, side!.Ports, log), (int?)null);
            if (failure is not null)
            {
                await ShowLastOutputAsync(bridge, log);
                await _docker.RemoveAsync(bridge);
                return ct.IsCancellationRequested
                    ? new SwapOutcome(false, false, "Cancelled", Cancelled: true)
                    : new SwapOutcome(false, true, failure, OldKeptRunning: true, ListensOn: listensOn);
            }
            // It passed: it comes back like the app would if it crashes.
            await _docker.UpdateRestartPolicyAsync(bridge, app.RestartPolicy);
        }
        // A rolling release: a share of the visitors first, stage by stage; then everyone, or back.
        if (with.Rollout is not null || resumed is not null)
        {
            var verdict = await RollOutAsync(app, bridge, with.Rollout, with.Deploy.Id, resumed, log, ct);
            if (verdict.End is null) return new SwapOutcome(false, false, null, Suspended: true);
            if (verdict.End != RolloutEnd.Done) return await RollBackAsync(app, with.Deploy.Id, verdict, log);
            _rolledOut[with.Deploy.Id] = verdict.State;
        }
        // Other apps reach it by the app's name now too.
        if (await _docker.AddNetworkAliasAsync(bridge, app.Slug) is { } aliasError) log.Line($"warning: other apps can't reach the new version by name yet ({aliasError}).");
        return await BridgeTakesOverAsync(app, image, env, ports, with, log, ct, main, bridge, previous);
    }

    /// <summary>
    /// The bridge's first step: the new version starts next to the old one, on a spare host port, only its web port published
    /// there and without the app's names on its networks. Not started when no port is free or docker run fails (the usual
    /// swap runs then).
    /// </summary>
    private async Task<(bool Started, ContainerSpec? Side)> StartBridgeAsync(AppDefinition app, string image, List<EnvValue> env, IReadOnlyList<PortMapping> ports,
        SwapContext with, DeployLog log, PortMapping main, string bridge)
    {
        // Ports the tunnel already sends somewhere, Gitberth's or not: the new version mustn't get anyone else's visitors.
        var routed = await domains.TunnelHostPortsAsync();
        ContainerSpec side;
        await _spareGate.WaitAsync(CancellationToken.None);
        try
        {
            if (await SpareAsync(routed) is not int spare)
            {
                log.Line("The swap takes a few seconds of downtime: no host port is free for the new version to start on first.");
                return (false, null);
            }
            // Only its web port, on the host only: that's where the tunnel reaches it, and nobody else needs it yet. And
            // without the app's names on its networks for now: other apps only reach it once it has passed its checks.
            side = Spec(app, image, env,
                [new PortMapping { Id = main.Id, AppId = main.AppId, ContainerPort = main.ContainerPort, Protocol = main.Protocol, Access = PortAccess.HostOnly, HostPort = spare, IsWeb = true }],
                with, name: bridge, restartPolicy: "no", bridge: true);
            log.Step($"Starting the new version next to the current one, on 127.0.0.1:{spare}, so visitors are served throughout");
            log.Line(side.ToDisplayString());
            var (args, processEnv) = side.BuildRunCommand();
            var run = await _docker.RunContainerAsync(args, new ProcessOptions { Environment = processEnv });
            if (!run.Ok)
            {
                await _docker.RemoveAsync(bridge);
                log.Line($"It couldn't start there ({run.ErrorText}), so the usual swap is used.");
                return (false, null);
            }
            // The kept map doesn't have this port yet: another deploy reads the containers' ports again before it picks one.
            hostPorts?.ForgetSaved();
        }
        finally
        {
            _spareGate.Release();
        }

        return (true, side);
    }

    /// <summary>
    /// The bridge's last steps, once the new version passed its checks (and its rolling release reached everyone): the app's
    /// domains go to it, the old container stops, and the new version starts again on the app's own port; then the domains
    /// go back to that port, and the temporary container goes.
    /// </summary>
    private async Task<SwapOutcome?> BridgeTakesOverAsync(AppDefinition app, string image, List<EnvValue> env, IReadOnlyList<PortMapping> ports,
        SwapContext with, DeployLog log, CancellationToken ct, PortMapping main, string bridge, string previous)
    {
        var name = app.ContainerName;
        log.Step($"Sending {string.Join(", ", await domains.HostnamesAsync(app.Id))} to the new version");
        var since = DateTime.UtcNow;
        var there = await domains.RouteToAsync(app.Id, bridge);
        if (!there.Moved)
        {
            foreach (var note in there.Report.Notes.Where(n => n.Problem)) log.Line("warning: " + note.Text);
            log.Line("The tunnel couldn't be pointed at the new version, so the usual swap is used.");
            // If the tunnel can't be put back either, the new version keeps serving whoever it gets until a later check moves them.
            await ComeHomeAsync(app, log);
            return null;
        }
        await WaitForTunnelAsync(there.Version is long version ? new TunnelChange(version, since) : null, log);
        // It might have stopped since its checks: then visitors go back to the old version, and the new one isn't shipped.
        var bridgeState = await _docker.InspectStateAsync(bridge);
        if (bridgeState is not { Running: true })
        {
            await ShowLastOutputAsync(bridge, log);
            await ComeHomeAsync(app, log);
            return new SwapOutcome(false, true, $"The new version stopped right after its checks{(bridgeState is null ? "" : $" (exit code {bridgeState.ExitCode})")}.", OldKeptRunning: true);
        }

        log.Step("Stopping the previous version");
        await _docker.StopAsync(name);
        var aside = await _docker.RenameAsync(name, previous);
        if (!aside.Ok)
        {
            await _docker.StartAsync(name);
            await ComeHomeAsync(app, log);
            return new SwapOutcome(false, false, "Couldn't move the old container aside: " + aside.ErrorText);
        }

        var spec = Spec(app, image, env, ports, with);
        log.Step($"Starting the new version on the app's own port, {main.HostPort}");
        log.Line(spec.ToDisplayString());
        var (ownArgs, ownEnv) = spec.BuildRunCommand();
        var started = await _docker.RunContainerAsync(ownArgs, new ProcessOptions { Environment = ownEnv });
        var failure = started.Ok ? null : "docker run failed: " + started.ErrorText;
        failure ??= await VerifyAsync(app, spec, log, ct);
        if (failure is not null)
        {
            await ShowLastOutputAsync(name, log);
            await _docker.RemoveAsync(name);
            var restored = await _docker.RenameAsync(previous, name);
            if (restored.Ok) restored = await _docker.StartAsync(name);
            // Visitors stay on the new version until the previous one answers on the app's port again.
            await ComeHomeAsync(app, log);
            return restored.Ok
                ? new SwapOutcome(false, true, failure)
                : new SwapOutcome(false, false, $"{failure} Restoring the previous container also failed: {restored.ErrorText}");
        }

        log.Step("Sending visitors back to the app's own port");
        await ComeHomeAsync(app, log);
        await _docker.RemoveAsync(previous);
        return new SwapOutcome(true, false, null);
    }

    private async Task WaitForTunnelAsync(TunnelChange? change, DeployLog? log)
    {
        if (change is null) return;
        if (await domains.WaitForTunnelAsync(change.Version, change.At, TunnelWait)) log?.Line("cloudflared runs the new route.");
        else log?.Line($"warning: cloudflared didn't confirm the new route within {TunnelWait.TotalSeconds:0} seconds, so Gitberth carried on.");
    }

    /// <summary>
    /// Where Gitberth reaches a container's web port: inside a container, by name on the shared network, which needs no
    /// host port; run directly, on localhost at its host port. Null when there's no web port, or, run directly, it isn't
    /// published.
    /// </summary>
    private (string Host, int Port, PortMapping Web)? WebAddress(string container, IReadOnlyList<PortMapping> ports) =>
        PortRules.WebOf(ports) is not { } web ? null
        : options.RunningInContainer ? (container, web.ContainerPort, web)
        : web.Access != PortAccess.Internal && web.HostPort is int hostPort ? ("localhost", hostPort, web)
        : null;

    /// <summary>
    /// Waits until a container accepts connections on the app's web port, so visitors are only sent to it once it can
    /// answer. Staying up isn't the same as listening: a JVM app, say, can take longer than the first check. Null once it
    /// listens, or when there's nothing to wait for (no web port, or outside a container one that isn't published), else
    /// why not. Returns at once when the container stops.
    /// </summary>
    private async Task<string?> ListeningAsync(string container, IReadOnlyList<PortMapping> ports, DeployLog? log)
    {
        if (ListenWait <= TimeSpan.Zero || WebAddress(container, ports) is not (var host, var number, var port)) return null;
        var until = DateTime.UtcNow + ListenWait;
        var said = false;
        while (true)
        {
            if (await Accepts(host, number)) return null;
            if (await _docker.InspectStateAsync(container) is not { Running: true }) return $"{container} stopped before it opened port {port.ContainerPort}.";
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return $"{container} didn't open port {port.ContainerPort} within {ListenWait.TotalSeconds:0} seconds.";
            if (!said) log?.Line($"Waiting for {container} to open port {port.ContainerPort}…");
            said = true;
            await Task.Delay(left < ListenPause ? left : ListenPause, CancellationToken.None);
        }
    }

    /// <summary>How long <see cref="ListeningAsync"/> waits between two tries.</summary>
    private static readonly TimeSpan ListenPause = TimeSpan.FromMilliseconds(500);

    /// <summary>Whether something accepts a TCP connection at host:port within 2 seconds; tests give a stand-in.</summary>
    internal Func<string, int, Task<bool>> Accepts { get; set; } = AcceptsAsync;

    private static async Task<bool> AcceptsAsync(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Sends the app's domains back to its own container once that answers, then removes the temporary one when
    /// cloudflared is off it. While the tunnel can't be changed, the temporary container keeps serving and stays;
    /// <see cref="TidyBridgesAsync"/> tries again.
    /// </summary>
    private async Task<bool> ComeHomeAsync(AppDefinition app, DeployLog? log)
    {
        var bridge = app.ContainerName + BridgeSuffix;
        // Unless the temporary container has stopped anyway, visitors only go back to one that answers.
        if (await ListeningAsync(app.ContainerName, app.Ports, log) is { } notYet && await _docker.InspectStateAsync(bridge) is { Running: true })
        {
            log?.Line($"warning: {notYet} Visitors stay on {bridge} for now; Gitberth moves them back on a later check.");
            logger.LogWarning("The domains of {App} stay on {Container}: {Why}", app.Slug, bridge, notYet);
            return false;
        }
        var since = DateTime.UtcNow;
        var home = await domains.RouteHomeAsync(app.Id);
        if (!home.Moved)
        {
            // No domain left (one removed during the deploy), and no route Gitberth wrote goes there: nobody is sent to it.
            if ((await domains.HostnamesAsync(app.Id)).Count == 0 && await RoutedToAsync(bridge) == false)
            {
                await _docker.RemoveAsync(bridge);
                log?.Line($"Removed {bridge}: the app has no domain any more.");
                return true;
            }
            foreach (var note in home.Report.Notes.Where(n => n.Problem)) log?.Line("warning: " + note.Text);
            log?.Line(home.Report.Targets is null
                ? $"warning: Gitberth couldn't check where the tunnel sends the app's domains, so {bridge} keeps running for now. It tries again on a later check."
                : $"warning: the tunnel still sends visitors to {bridge}, so it keeps running for now. Gitberth moves them back and removes it on a later check.");
            logger.LogWarning("The domains of {App} may still go to {Container}; it stays until they're moved back", app.Slug, bridge);
            return false;
        }
        // When this sync had nothing left to change (an earlier one moved them), what cloudflared must run is the last change.
        await WaitForTunnelAsync(home.Version is long version ? new TunnelChange(version, since) : domains.LastTunnelChange, log);
        await _docker.RemoveAsync(bridge);
        log?.Line($"Removed {bridge}");
        if (log is null) logger.LogInformation("Removed {Container}: the domains of {App} are back on its own container", bridge, app.Slug);
        return true;
    }

    /// <summary>
    /// Whether a route Gitberth wrote (an app's domain, or a removed one still on its way out) goes to a port the container
    /// publishes; null when Docker can't say.
    /// </summary>
    private async Task<bool?> RoutedToAsync(string container)
    {
        var (containers, error) = await _docker.ListContainersAsync(managedOnly: true);
        if (error is not null) return null;
        var ports = DockerCli.ParsePublishedPorts(containers.FirstOrDefault(c => c.Name == container)?.Ports ?? "").ToHashSet();
        return (await domains.RoutedHostPortsAsync()).Any(r => ports.Contains(r.Port));
    }

    /// <summary>
    /// Removes temporary containers that deploys left behind (Gitberth restarted in the middle of one, or the tunnel couldn't
    /// be changed back), once the app's domains no longer go to them. Only containers labelled as one count, so no other
    /// container is ever touched. An app whose deploy is swapping right now is skipped.
    /// </summary>
    public async Task TidyBridgesAsync(CancellationToken ct = default)
    {
        if (await BridgeLabelsAsync(ct) is not { } labels) return;
        var owners = labels.Where(l => l.GetValueOrDefault("gitberth.managed") == "true" && l.GetValueOrDefault(ContainerSpecFactory.BridgeLabel) == "true")
            .Select(l => l.GetValueOrDefault("gitberth.app")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (owners.Count == 0) return;
        List<AppDefinition> all;
        // An app whose rolling release is under way (or goes on after a restart) keeps its new version: it isn't a leftover.
        HashSet<int> rolling;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            all = await db.Apps.AsNoTracking().Include(a => a.Ports).ToListAsync(ct);
            rolling = (await DomainService.RollingAsync(db, ct)).Keys.ToHashSet();
        }
        foreach (var app in all.Where(a => owners.Contains(a.Slug) && !rolling.Contains(a.Id)))
        {
            using var held = await locks.TryAcquireAsync(app.Id);
            if (held is not null) await TidyBridgeAsync(app, log: null);
        }
    }

    // Every container's labels: from the list the loops share (kept while Docker's events are followed), else the docker
    // CLI's. None when Docker can't be read.
    private async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>?> BridgeLabelsAsync(CancellationToken ct)
    {
        if (containers is null)
        {
            var (listed, error) = await _docker.ListContainersAsync(managedOnly: true, ct);
            return error is null ? listed.Select(c => c.Labels).ToList() : null;
        }
        try
        {
            return (await containers.ListAsync(ContainerSnapshot.Followed, ct)).Select(c => c.Labels).ToList();
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or System.Text.Json.JsonException or IOException)
        {
            return null;
        }
    }

    private async Task TidyBridgeAsync(AppDefinition app, DeployLog? log)
    {
        var bridge = app.ContainerName + BridgeSuffix;
        if (!await _docker.ContainerExistsAsync(bridge)) return;
        if (await domains.EnabledAsync())
        {
            await ComeHomeAsync(app, log);
            return;
        }
        // Domains are turned off, so Gitberth leaves the tunnel alone: the container only goes once no route Gitberth wrote goes to it.
        if (await RoutedToAsync(bridge) != false) return;
        await _docker.RemoveAsync(bridge);
        log?.Line($"Removed {bridge}, left by an earlier deploy");
        if (log is null) logger.LogInformation("Removed {Container}, left by an earlier deploy", bridge);
    }

    /// <summary>
    /// Makes sure the app's domains reach the container that's now running (a changed host port moves its routes). A
    /// problem here is reported in the log but never fails a deploy that worked. Skipped while domains are turned off.
    /// </summary>
    private async Task RouteDomainsAsync(AppDefinition app, DeployLog log)
    {
        try
        {
            if (!await domains.EnabledAsync()) return;
            var hostnames = await domains.HostnamesAsync(app.Id);
            // Any app's domains, and removed ones still on their way out: a deploy can change which container answers on a port.
            if (!await domains.AnyAsync()) return;
            var report = await domains.SyncAsync(CancellationToken.None);
            var notes = report.Notes.Where(n => n.Hostname is null || hostnames.Contains(n.Hostname)).ToList();
            foreach (var note in notes) log.Line(note.Problem ? "warning: " + note.Text : note.Text);
            if (hostnames.Count > 0 && !notes.Any(n => n.Problem)) log.Line($"Domains: {string.Join(", ", hostnames)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Routing the domains of {App} failed", app.Slug);
            log.Line("warning: the app's domains couldn't be checked: " + ex.Message);
        }
    }

    /// <summary>
    /// Whether an app a deploy just built still needs a build: its build settings were saved differently while it ran
    /// (<see cref="AppService.Fingerprint"/>), or, with Vercel's variables on, another domain is its main one now than the
    /// one the build put in the image. False once the app is gone.
    /// </summary>
    /// <param name="saved">The build settings saved now; null when the app is gone.</param>
    internal static bool StillNeedsBuild(string ran, string? saved, bool vercel, string? builtMain, string? mainNow) =>
        saved is not null && (saved != ran || vercel && mainNow != builtMain);

    /// <summary>
    /// The port to move a container port to when the app now listens elsewhere (another folder, framework or EXPOSE
    /// line), or null to leave it. Only a port detection picked moves; one set by hand stays.
    /// </summary>
    internal static int? PortToFollow(int current, int? lastDetected, string? lastKind, int detected)
    {
        if (detected == current) return null;
        return (lastDetected ?? DefaultPort(lastKind)) == current ? detected : null;
    }

    /// <summary>
    /// The web port and the container port it moves to when the app now listens elsewhere: only while it's still on the
    /// port detection picked (<see cref="PortToFollow"/>), however many ports the app has, and never onto a port another of
    /// them already has, UDP or not: an image Gitberth labelled before the web marker names the app's first port by ID,
    /// whatever its protocol. Null when nothing moves, as for a worker without a web port.
    /// </summary>
    internal static (PortMapping Web, int To)? Follow(IReadOnlyCollection<PortMapping> ports, int? lastDetected, string? lastKind, int detected)
    {
        if (PortRules.WebOf(ports) is not { } web || PortToFollow(web.ContainerPort, lastDetected, lastKind, detected) is not int to) return null;
        return ports.Any(p => p != web && p.ContainerPort == to) ? null : (web, to);
    }

    // What detection gives each kind of app, for apps added before Gitberth remembered the port it picked.
    private static int? DefaultPort(string? kind) => Enum.TryParse<ProjectKind>(kind, out var k)
        ? k switch
        {
            ProjectKind.Static or ProjectKind.NodeSpa or ProjectKind.DotNetWasm => 80,
            ProjectKind.NextJs or ProjectKind.Nuxt or ProjectKind.SvelteKit or ProjectKind.NodeServer => 3000,
            ProjectKind.DotNetWeb => 8080,
            ProjectKind.Railpack => Railpack.RailpackRelease.DefaultPort,
            _ => null,
        }
        : null;

    /// <summary>The container must stay up (no exit, no restart, healthy) and answer its health URL if one is set.</summary>
    private async Task<string?> VerifyAsync(AppDefinition app, ContainerSpec spec, DeployLog log, CancellationToken ct)
    {
        log.Step($"Checking that it stays up for {StableFor.TotalSeconds:0} seconds…");
        var until = DateTime.UtcNow + StableFor;
        ContainerState? state = null;
        while (DateTime.UtcNow < until || state?.Health == "starting")
        {
            if (ct.IsCancellationRequested) return "Cancelled while checking the new container.";
            await Task.Delay(StatePoll, CancellationToken.None);
            state = await _docker.InspectStateAsync(spec.Name);
            if (state is null) return "The new container disappeared.";
            state = await AsItEndedAsync(state);
            if (state.OomKilled) return "The new container ran out of memory. Raise its memory limit.";
            if (!state.Running || state.RestartCount > 0) return $"The new container exited (code {state.ExitCode}).";
            if (state.Health == "unhealthy") return "The image's HEALTHCHECK reports unhealthy.";
            if (DateTime.UtcNow > until + HealthTimeout) return "The image's HEALTHCHECK never reported healthy.";
        }
        return await HealthPathAsync(app, spec.Name, spec.Ports, log, ct);
    }

    /// <summary>
    /// The state with what the container ended with, when Docker has started it again since: a start clears the exit code and
    /// the out of memory mark, so its crash would read as "exited (code 0)". The engine's events still have both.
    /// </summary>
    private async Task<ContainerState> AsItEndedAsync(ContainerState state)
    {
        if (state is not { RestartCount: > 0, ExitCode: 0, OomKilled: false, Id: { Length: > 0 } id }) return state;
        var endings = (await _docker.EndingsAsync(id, CancellationToken.None)).StdOut.Split('\n').Select(DockerApi.ParseEvent).OfType<Health.ContainerEvent>().ToList();
        return state with { ExitCode = endings.LastOrDefault(e => e.Action == "die")?.ExitCode ?? 0, OomKilled = endings.Any(e => e.Action == "oom") };
    }

    /// <summary>The app's health URL on the container's web port, when the app has one; null once it answers (or there's none).</summary>
    /// <param name="asLocalhost">
    /// Asks as localhost (its Host header): a Compose app's container is called gb-&lt;app&gt;_&lt;service&gt;, and a name with
    /// '_' in it isn't a host name to Django or Nextcloud, which answer such a request 400 whatever they allow. Every app
    /// takes localhost.
    /// </param>
    private async Task<string?> HealthPathAsync(AppDefinition app, string container, IReadOnlyList<PortMapping> ports, DeployLog log, CancellationToken ct,
        bool asLocalhost = false)
    {
        if (string.IsNullOrWhiteSpace(app.HealthCheckPath)) return null;
        if (WebAddress(container, ports) is not (var host, var number, _))
        {
            log.Line(PortRules.WebOf(ports) is null
                ? "The app has no web port, so the health URL check is skipped."
                : "The web port isn't published, and Gitberth runs outside Docker here, so the health URL check is skipped.");
            return null;
        }
        return await HealthAtAsync(app, host, number, async () => await _docker.InspectStateAsync(container) is { Running: true }, log, ct, asLocalhost);
    }

    /// <summary>The app's health URL at host:port, while <paramref name="running"/> says it runs; null once it answers (or there's none).</summary>
    private async Task<string?> HealthAtAsync(AppDefinition app, string host, int number, Func<Task<bool>> running, DeployLog log, CancellationToken ct,
        bool asLocalhost = false)
    {
        if (string.IsNullOrWhiteSpace(app.HealthCheckPath)) return null;
        var path = app.HealthCheckPath.StartsWith('/') ? app.HealthCheckPath : "/" + app.HealthCheckPath;
        var url = $"http://{host}:{number}{path}";
        log.Step($"Checking {url}{(asLocalhost ? " (as localhost)" : "")}");
        var client = httpFactory.CreateClient("health");
        var deadline = DateTime.UtcNow + HealthTimeout;
        var last = "";
        while (DateTime.UtcNow < deadline)
        {
            if (ct.IsCancellationRequested) return "Cancelled while checking the new container.";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (asLocalhost) request.Headers.Host = $"localhost:{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                using var response = await client.SendAsync(request, CancellationToken.None);
                if ((int)response.StatusCode < 400)
                {
                    log.Line($"Health check OK ({(int)response.StatusCode})");
                    return null;
                }
                last = $"HTTP {(int)response.StatusCode}";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                last = ex.Message;
            }
            if (!await running()) return "The new container exited during the health check.";
            await Task.Delay(2000, CancellationToken.None);
        }
        return $"Health check failed for {url}: {last}";
    }

    /// <summary>
    /// Keeps the images of the last <see cref="KeepImages"/> different successful deploys, for rollback. Counted by image,
    /// so restarts and settings changes that reuse the current one don't push older images out. Returns the tags it removed.
    /// </summary>
    internal async Task<List<string>> PruneImagesAsync(GitberthDb db, AppDefinition app)
    {
        var removed = new List<string>();
        try
        {
            var keep = await db.Deployments.AsNoTracking()
                .Where(d => d.AppId == app.Id && d.Status == DeployStatus.Succeeded && d.ImageTag != null)
                .GroupBy(d => d.ImageTag!)
                .Select(g => new { Tag = g.Key, Last = g.Max(d => d.Id) })
                .OrderByDescending(t => t.Last)
                .Take(KeepImages)
                .Select(t => t.Tag)
                .ToListAsync();
            var keepSet = keep.ToHashSet(StringComparer.Ordinal);
            if (app.CurrentImage is not null) keepSet.Add(app.CurrentImage);
            foreach (var tag in await _docker.ListImageTagsAsync(app.ImageRepository))
            {
                if (!keepSet.Contains(tag) && (await _docker.RemoveImageAsync(tag)).Ok) removed.Add(tag);
            }
            await _docker.PruneDanglingImagesAsync(app.Slug);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Image cleanup failed for {App}", app.Slug);
        }
        return removed;
    }

    private static async Task SetStatusAsync(GitberthDb db, Deployment dep, DeployStatus status)
    {
        dep.Status = status;
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
