using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.MoveIn.Hosts;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.SharedVariables;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.MoveIn;

/// <summary>A repo a move makes apps from (<see cref="MoveInService.Repos"/>): its URL as the review has it, and the apps made from it.</summary>
/// <param name="Key">The repo however it's written (with .git, a / at the end, in capitals): one check for all of them.</param>
public sealed record MoveRepo(string Key, string Url, IReadOnlyList<string> Apps);

/// <summary>
/// A repo as Gitberth read it, the way making an app from it reads it (<see cref="MoveInService.CheckReposAsync"/>): its
/// name and host, and why it can't be read, when it can't.
/// </summary>
/// <param name="Name">owner/repo as people read it; the URL when it isn't one Gitberth can read.</param>
/// <param name="Host">Its host; null when the URL isn't a repository's.</param>
/// <param name="Why">Why it can't be read, in Gitberth's words; null when it can.</param>
/// <param name="Refusal">How the host said no, when it did: a token can change that.</param>
/// <param name="HadToken">Gitberth signed in to the host with the token it has for it.</param>
public sealed record RepoAccess(string Url, string Name, GitHost? Host, string? Why = null, RepoRefusal? Refusal = null, bool HadToken = false)
{
    public bool Ok => Why is null;

    /// <summary>
    /// The names of the repo's own variables on its Git host that a deploy uses (GitHub's repo variables, GitLab's CI/CD
    /// ones), when they were asked for (<see cref="MoveInService.CheckReposAsync"/>): a value moved in of the same name wins
    /// over each, and the review says so.
    /// </summary>
    public IReadOnlyList<string> Variables { get; init; } = [];
}

/// <summary>A move started (<see cref="MoveInService.StartAsync"/>), or not: then the repos it read, some of them unreadable.</summary>
public sealed record MoveStart(MoveJob? Job, IReadOnlyList<RepoAccess> Repos);

/// <summary>A token typed on the review (<see cref="MoveInService.SaveTokenAsync"/>): saved or not, and what to say.</summary>
public sealed record TokenTried(bool Saved, string Message);

/// <summary>A deploy as it is now (<see cref="IMoveSteps.DeploymentAsync"/>): where it's got to, and why it failed when it did.</summary>
internal sealed record DeployNow(DeployStatus Status, string? Error = null)
{
    /// <summary>It hasn't ended yet.</summary>
    public bool Active => Status is DeployStatus.Queued or DeployStatus.Cloning or DeployStatus.Building or DeployStatus.Starting;
}

/// <summary>
/// Whether a running app answers now (<see cref="IMoveSteps.AnswerAsync"/>): asked as Gitberth reaches it (its health path, or
/// its web port's root), and said at the address Gitberth shows for it.
/// </summary>
/// <param name="Up">It answered (below 500), or there's nothing to ask: no web port, or no way to reach it from here.</param>
/// <param name="Address">Its LAN address (http://192.168.1.10:3001); for a private web app, its name on Gitberth's network; null for a worker.</param>
/// <param name="Problem">Why not, in the uptime checks' words: "Not reachable", "Server error 502", "Timed out".</param>
/// <param name="Inside">Only Gitberth's other apps reach it (a private web app): <see cref="Address"/> is its name there.</param>
internal sealed record AppAnswer(bool Up, string? Address, string? Problem = null, bool Inside = false);

/// <summary>What moving a project in asks of the rest of Gitberth; the tests stand in for it.</summary>
internal interface IMoveSteps
{
    /// <summary>
    /// Reads the repo as making its app will (GitAppFactory.ReadRepoAsync), with the sign-in saved for its host, or with
    /// <paramref name="token"/> in place of GitHub's or GitLab's: the repo it is. Throws as that does: GitAppException for a
    /// URL that isn't a repository's, GitException for one git can't read.
    /// </summary>
    Task<RepoRef> ReadRepoAsync(string url, string? token, CancellationToken ct);

    /// <summary>Saves GitHub's or GitLab's token as Settings saves it (GitTokens): whether it was, and what to say.</summary>
    Task<TokenTried> SaveTokenAsync(GitHost host, string token, CancellationToken ct);

    /// <summary>
    /// The repos the apps here already deploy from on GitHub, or on Gitberth's GitLab, as URLs <see cref="ReadRepoAsync"/>
    /// takes: what a new token for that host must still read, as Gitberth keeps one token per host.
    /// </summary>
    Task<IReadOnlyList<string>> DeployedReposAsync(GitHost host, CancellationToken ct);

    /// <summary>Makes a repo's app (GitAppFactory). Throws <see cref="GitAppException"/> with why it wasn't made.</summary>
    Task<GitAppMade> CreateAppAsync(GitAppRequest request, CancellationToken ct);

    /// <summary>
    /// Makes an image's app as New app › Registry image makes one (<see cref="MoveImages"/>), created but not started: its
    /// first start is the move's last step. Throws <see cref="GitAppException"/> with why it wasn't made.
    /// </summary>
    Task<ImageAppMade> CreateImageAppAsync(ServiceImage service, MovedFrom from, CancellationToken ct);

    /// <summary>Starts an app the move made from an image: null, or why it didn't start.</summary>
    Task<string?> StartAsync(int appId, CancellationToken ct);

    /// <summary>Adds a shared variable that only the apps picking it get; its ID. Throws ArgumentException with why it can't be.</summary>
    Task<int> SaveSharedAsync(SharedEdit edit, CancellationToken ct);

    Task PickSharedAsync(string appKey, int variableId, CancellationToken ct);

    Task<ReleaseSaved> SaveReleaseAsync(string appKey, string command, CancellationToken ct);

    Task<JobOutcome> AddScheduleAsync(string appKey, JobInput input, CancellationToken ct);

    Task<DatabaseDone> AddDatabaseAsync(string appKey, DatabaseRequest request, CancellationToken ct);

    /// <summary>
    /// The app's environments that last (Vercel's custom environments): each added with the branch it follows, then the
    /// variables that are its own. Returns what couldn't be done, in the review's words.
    /// </summary>
    Task<IReadOnlyList<string>> AddEnvironmentsAsync(int appId, IReadOnlyList<MoveEnvironment> environments, IReadOnlyList<MoveVariable> variables, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(environments.Select(e => $"the environment {e.Name} wasn't added: add it on the app's Environments tab").ToList());

    /// <summary>The Postgres servers a database can move to: each one Gitberth can use, with how many of its apps' databases it has.</summary>
    Task<IReadOnlyList<MoveServer>> ServersAsync(CancellationToken ct);

    /// <summary>
    /// Sets up a Postgres server as Settings › Databases' Create a Postgres server does (one under way is waited for
    /// instead), then waits until Gitberth can sign in to it: its container, or why it didn't come to be.
    /// </summary>
    Task<ServerMade> NewServerAsync(CancellationToken ct);

    /// <summary>The MySQL servers a MySQL database can move to: each one Gitberth can use, with how many of its apps' databases it has.</summary>
    Task<IReadOnlyList<MoveServer>> MySqlServersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MoveServer>>([]);

    /// <summary>Sets up a MySQL server as Settings › Databases' Create a MySQL server does, then waits until Gitberth can sign in to it.</summary>
    Task<ServerMade> NewMySqlServerAsync(CancellationToken ct) => Task.FromResult(new ServerMade(null, "Gitberth can't set up a MySQL server from here."));

    /// <summary>The MongoDB servers a MongoDB database can move to: each one Gitberth can use, with how many of its apps' databases it has.</summary>
    Task<IReadOnlyList<MoveServer>> MongoServersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MoveServer>>([]);

    /// <summary>Sets up a MongoDB server as Settings › Databases' Create a MongoDB server does, then waits until Gitberth can sign in to it.</summary>
    Task<ServerMade> NewMongoServerAsync(CancellationToken ct) => Task.FromResult(new ServerMade(null, "Gitberth can't set up a MongoDB server from here."));

    /// <summary>The version of the Postgres a connection string names (170004), asked from a server here; null when it can't be told.</summary>
    Task<int?> SourceVersionAsync(string url, CancellationToken ct);

    /// <summary>The names of the repo's own variables on its Git host a deploy uses (GitHub's repo variables…); none when they can't be read.</summary>
    Task<IReadOnlyList<string>> RepoVariablesAsync(RepoRef repo, CancellationToken ct);

    /// <summary>What a host driver's stand-in sets on an app whose database is made here (<see cref="IHostDriverStandIn"/>).</summary>
    Task<IReadOnlyList<GitAppVariable>> StandInAsync(StandInAsk ask, CancellationToken ct);

    Task<string?> ConnectionStringAsync(int appId, int databaseId, CancellationToken ct);

    Task<ImportResult> ImportAsync(int appId, int databaseId, string sourceUrl, CancellationToken ct);

    /// <summary>Sets a new app's own variables, each in its scope, over one of the same name and scope.</summary>
    Task SetVariablesAsync(int appId, IReadOnlyList<GitAppVariable> variables, CancellationToken ct);

    /// <summary>Why domains can't be added now (turned off, no Cloudflare token), or null.</summary>
    Task<string?> DomainsBlockedAsync(CancellationToken ct);

    /// <summary>Adds a domain to the app: null, or why it wasn't added.</summary>
    Task<string?> AddDomainAsync(int appId, string hostname, CancellationToken ct);

    /// <summary>Turns on a domain's redirect twin (www.example.com → example.com): null, or why not.</summary>
    Task<string?> RedirectAsync(int appId, string hostname, CancellationToken ct);

    Task<string?> SetMainDomainAsync(int appId, string hostname, CancellationToken ct);

    /// <summary>Queues the app's first deploy; its number.</summary>
    Task<int> DeployAsync(int appId, CancellationToken ct);

    /// <summary>A deploy as it is now; null when it isn't there.</summary>
    Task<DeployNow?> DeploymentAsync(int deploymentId, CancellationToken ct);

    /// <summary>
    /// Whether the app answers now, asked as Gitberth reaches it, and the address Gitberth shows for it on the LAN
    /// (<paramref name="baseUri"/>: where the page that started the move was opened, for this host's LAN address).
    /// </summary>
    Task<AppAnswer> AnswerAsync(int appId, string? baseUri, CancellationToken ct);

    /// <summary>
    /// Gives a moved web app a sites address once it answers, as its page's Site name card does (a random name, or one after
    /// the app's, as Settings › Sites says): its address (https://3fa9.example.net), or null when Sites has no domain here.
    /// Throws with why it couldn't.
    /// </summary>
    Task<string?> SitesAddressAsync(int appId, string appName, CancellationToken ct);

    /// <summary>
    /// What an app's code says: the database drivers it uses that only reach their own host (<see cref="HostDrivers"/>),
    /// and whether its folder has a Dockerfile of its own, which its build uses as it is. Read from a shallow clone of the
    /// repo's branch (its default when none is given), deleted after. Throws as reading the repo does.
    /// </summary>
    Task<AppCode> CodeAsync(string url, string? branch, string? folder, CancellationToken ct);

    /// <summary>The time zone scheduled commands run in (Gitberth's).</summary>
    string ScheduleZone { get; }
}

/// <summary>
/// Moves projects in from another host (the Move in page): <see cref="Start"/> runs a <see cref="MoveJob"/> in the
/// background, project by project, in the plan's order: shared variables, each service's app (a Cron service a scheduled
/// command of the app with its code), release commands, schedules, databases (and their data), private names, domains,
/// then each app's first deploy, followed once every project's are queued until the app answers (<see cref="DeployWait"/>,
/// <see cref="AnswerWait"/>), its step saying where it came up or why it didn't. One failure fails its step and what
/// depends on it, never the move: the rest goes on, and the job says what's left to do; a project that made none of its
/// apps wasn't moved in, and says why. Nothing secret goes into a step, the log or the audit log, which gets one line per
/// project ("Moved in shop from Vercel: 2 apps, 1 database, 3 domains", or "Didn't move in shop from Vercel:" and why)
/// besides each app's own. Every variable of a host that builds with them all reaches the app's build too
/// (<see cref="MoveVariables.AtBuild"/>). Before the move, the review reads each repo the apps are made from as making them
/// will (<see cref="CheckReposAsync"/>), and each app's code for a database driver that only reaches its own host
/// (<see cref="ReadCodeAsync"/>); the move reads the repos again as it starts (<see cref="StartAsync"/>). What happens to
/// each database is the owner's pick, never the move's (<see cref="StillToPick"/>): one made here goes on the server picked,
/// or a new one the move sets up first, and every variable that held the old one's address or a part of it gets the new
/// one's in every scope it had, a URL's query fixed for a server here (<see cref="MovedUrls"/>), but for Gitberth's own
/// variable of it, which Gitberth sets at every deploy: one value of each name.
/// </summary>
public sealed class MoveInService
{
    private readonly IMoveSteps _steps;
    private readonly ILogger<MoveInService> _logger;
    private readonly Audit.AuditLog? _audit;
    // Settings › Features: the hosts a move may start from (none until turned on); null in tests that don't set it.
    internal MoveInFeatures? Features { get; init; }
    private readonly ConcurrentDictionary<string, MoveJob> _jobs = new(StringComparer.Ordinal);
    private MoveJob? _newest;

    public MoveInService(IEnumerable<IMoveSource> sources, GitAppFactory factory, SharedVariableService shared, ReleaseCommands releases, CommandJobs jobs,
        DatabaseService databases, DomainService domains, AppActions actions, IDbContextFactory<GitberthDb> dbFactory, SecretProtector protector,
        AppCreator creator, Images.ImageService images, Lazy<AppSettingsService> settings, GitTokens tokens, GitClient git, GitberthOptions options,
        AppService apps, Network.AddressBook book, IHttpClientFactory http, DatabaseServers servers, RepoVariables repoVariables, ILogger<MoveInService> logger,
        Sites.SiteService? sites = null, Audit.AuditLog? audit = null, IHostDriverStandIn? standIn = null, MoveInFeatures? features = null, MySqlServers? mysql = null,
        MongoServers? mongo = null, Previews.PreviewService? previews = null)
        : this(sources, new LiveSteps(factory, shared, releases, jobs, databases, domains, actions, dbFactory, protector, new MoveImages(creator, images), settings, tokens,
            git, options, apps, book, http, servers, repoVariables, standIn ?? new NoHostDriverStandIn(), sites, mysql, mongo, previews), logger, audit)
    {
        Features = features;
    }

    internal MoveInService(IEnumerable<IMoveSource> sources, IMoveSteps steps, ILogger<MoveInService> logger, Audit.AuditLog? audit = null)
    {
        Sources = sources.ToList();
        _steps = steps;
        _logger = logger;
        _audit = audit;
    }

    /// <summary>The hosts Gitberth can read, each once.</summary>
    public IReadOnlyList<IMoveSource> Sources { get; }

    /// <summary>The source that reads the host, or null when this Gitberth has none for it yet.</summary>
    public IMoveSource? SourceFor(HostKind host) => Sources.FirstOrDefault(s => s.Host == host);

    /// <summary>A move by its ID (the page's address), running or done since Gitberth started; null for none.</summary>
    public MoveJob? JobFor(string? id) => id is not null && _jobs.TryGetValue(id, out var job) ? job : null;

    /// <summary>The newest move since Gitberth started, for the page to show when it's opened again.</summary>
    public MoveJob? Newest => Volatile.Read(ref _newest);

    /// <summary>How long a first deploy is followed, from when the move starts following it, before the move stops waiting for it.</summary>
    internal TimeSpan DeployWait { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>How long an app that started is asked, until it answers, before its step says it didn't.</summary>
    internal TimeSpan AnswerWait { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>How often a deploy, and then its app, is asked again.</summary>
    internal TimeSpan PollEvery { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Starts moving the projects in, as the review left them (each item's Include, each datastore's Choice, the values
    /// typed). The job works on its own copy, and drops the token, the connection strings and the values once every app is
    /// made and its first deploy queued; then it follows the deploys until each app answers, and ends.
    /// </summary>
    /// <param name="baseUri">Where the page that started it was opened: the LAN address the apps came up on is said as the pages say it.</param>
    /// <exception cref="ArgumentException">A database the move would make or keep has no choice picked yet (<see cref="StillToPick"/>).</exception>
    public MoveJob Start(HostAccess access, IReadOnlyList<MoveProject> projects, string? baseUri = null)
    {
        if (Unpicked(projects) is { Count: > 0 } unpicked) throw new ArgumentException(PickLine(unpicked));
        var copies = projects.Select(MoveCopies.Of).ToList();
        var runs = copies.Select(Plan).ToList();
        // One new Postgres server a move, however many of its databases go on it: set up when the first of them needs it.
        var server = new Lazy<Task<ServerMade>>(() => _steps.NewServerAsync(CancellationToken.None));
        foreach (var run in runs) run.ServerSetUp = server;
        var mysqlServer = new Lazy<Task<ServerMade>>(() => _steps.NewMySqlServerAsync(CancellationToken.None));
        foreach (var run in runs) run.MySqlSetUp = mysqlServer;
        var mongoServer = new Lazy<Task<ServerMade>>(() => _steps.NewMongoServerAsync(CancellationToken.None));
        foreach (var run in runs) run.MongoSetUp = mongoServer;
        var job = new MoveJob(Guid.NewGuid().ToString("N")[..12], access, copies, runs.SelectMany(r => r.All).ToList()) { BaseUri = baseUri };
        _jobs[job.Id] = job;
        Volatile.Write(ref _newest, job);
        // As whoever asked: the job carries their audit actor with it.
        job.Completion = Task.Run(async () =>
        {
            try
            {
                foreach (var run in runs)
                {
                    try
                    {
                        await MoveAsync(job, run);
                    }
                    catch (Exception ex)
                    {
                        // A step's own failure is caught where it runs: this is a fault of the mover's, said once.
                        _logger.LogError("Moving in {Project} stopped: {Why}", run.Project.Name, Masking.Text(ex.Message));
                        foreach (var step in run.All.Where(s => s.State is MoveStepState.Waiting or MoveStepState.Running))
                            job.Set(step, MoveStepState.Skipped, "Not done: the move of this project stopped.");
                        run.Following.Clear();
                        job.Left(run.Project.Name, $"{run.Project.Name}: the move stopped part way. Check what was made, and finish the rest by hand.");
                        if (run.Made.Count == 0) job.NotMovedIn(run.Project.Name, "The move stopped before any of its apps was made.");
                    }
                }
                // Following the deploys needs nothing secret: the token and the values go now, not minutes later.
                job.Forget();
                await Task.WhenAll(runs.SelectMany(run => run.Following.Select(f => FollowAsync(job, run, f))));
            }
            finally
            {
                // Done from this last change on: the page that draws it again shows the end.
                job.End();
            }
        });
        return job;
    }

    /// <summary>
    /// Starts the move once every repo its apps are made from can be read, read again now (a token could have gone since
    /// the review): the job; or, when one can't be read, no job, nothing made, and what was read.
    /// </summary>
    /// <param name="baseUri">Where the page that starts it was opened (<see cref="Start"/>).</param>
    public async Task<MoveStart> StartAsync(HostAccess access, IReadOnlyList<MoveProject> projects, string? baseUri = null, CancellationToken ct = default)
    {
        // A host Settings › Features has off isn't moved from, however the move was asked for.
        if (Features is not null && !await Features.IsOnAsync(access.Host, ct))
            throw new InvalidOperationException($"Move in from {MoveInFeatures.NameOf(access.Host)} is off: turn it on in Settings › Features first.");
        var repos = await CheckReposAsync(Repos(projects).Select(r => r.Url), ct);
        return new MoveStart(repos.All(r => r.Ok) ? Start(access, projects, baseUri) : null, repos);
    }

    /// <summary>The key of the review's Netlify Blobs datastore, which an app's code (not a variable) tells.</summary>
    public const string NetlifyBlobsKey = "netlify-blobs";

    /// <summary>
    /// Netlify Blobs on the review, from the apps' code as it's read (<paramref name="code"/>, by app key): no variable names
    /// it (Netlify's runtime gives it its store), so a Netlify project whose ticked apps use @netlify/blobs gets a file store
    /// the owner leaves on Netlify or starts empty here as file storage, used by those apps; one none uses any more goes.
    /// Its files never come: they can't be read into S3 from here. Other hosts have nothing of the kind.
    /// </summary>
    public static void FileStores(MoveProject p, IReadOnlyDictionary<string, AppCode> code)
    {
        if (p.Host != HostKind.Netlify) return;
        var users = p.Services.Where(s => s.Include && s.Role != ServiceRole.Cron && code.GetValueOrDefault(s.Key)?.FileStore == HostDrivers.NetlifyBlobs).ToList();
        var store = p.Datastores.FirstOrDefault(d => d.Key == NetlifyBlobsKey);
        if (users.Count == 0)
        {
            if (store is not null) p.Datastores.Remove(store);
            return;
        }
        if (store is null)
        {
            store = new MoveDatastore
            {
                Key = NetlifyBlobsKey,
                Kind = DatastoreKind.Storage,
                Name = "Netlify Blobs",
                Unreachable = "Left on Netlify, its files stay there; the app reaches them from here only when its code gives getStore() the site's ID and a token. " +
                              "Started empty here instead, the app gets file storage of its own (an S3 bucket: S3_ENDPOINT, S3_BUCKET and its key), and its code " +
                              "talks to S3 rather than @netlify/blobs. Netlify Blobs' files don't come.",
                Suggested = DataChoice.Keep,
            };
            p.Datastores.Add(store);
        }
        store.UsedBy.Clear();
        store.UsedBy.AddRange(users.Select(s => new DatastoreUse(s.Key, "NETLIFY_BLOBS_CONTEXT")));
    }

    // ---- Each database's choice on the review: what happens to it, and where it goes ----

    /// <summary>
    /// The choice the move makes for a database: the owner's (<see cref="MoveDatastore.Pick"/>), or Leave it where it is for a
    /// kind Gitberth doesn't make (the only one there is); a Redis copied starts empty. Null while it isn't picked.
    /// </summary>
    public static DataChoice? ChoiceOf(MoveDatastore d) => d.Kind switch
    {
        DatastoreKind.Postgres => d.Pick,
        DatastoreKind.MySql => d.Pick,
        DatastoreKind.Mongo => d.Pick,
        DatastoreKind.Redis => d.Pick == DataChoice.Copy ? DataChoice.Empty : d.Pick,
        // File storage starts empty here: a file store's files never come (they can't be read into S3 from here).
        DatastoreKind.Storage => d.Pick == DataChoice.Copy ? DataChoice.Empty : d.Pick,
        _ => DataChoice.Keep,
    };

    /// <summary>The databases a choice must be picked for before the move: a Postgres or Redis that a ticked app of a ticked project uses, with none picked.</summary>
    public static IReadOnlyList<MoveDatastore> Unpicked(IEnumerable<MoveProject> projects) =>
        projects.SelectMany(p => p.Datastores.Where(d => ChoiceOf(d) is null && ComesUp.UsersOf(p, d).Count > 0)).ToList();

    /// <summary>"Pick what happens to neondb.", "Pick what happens to neondb and cache."</summary>
    public static string PickLine(IReadOnlyList<MoveDatastore> unpicked) => $"Pick what happens to {Join(unpicked.Select(d => d.Name).Distinct().ToList())}.";

    /// <summary>
    /// What's still to pick on the review before Move in can go, a line each: what happens to each database a ticked app
    /// uses ("Pick what happens to neondb."), then where each Postgres made here goes ("Pick where neondb goes."). Empty when
    /// everything is picked.
    /// </summary>
    public static IReadOnlyList<string> StillToPick(IEnumerable<MoveProject> projects)
    {
        var list = projects.ToList();
        var lines = new List<string>();
        if (Unpicked(list) is { Count: > 0 } unpicked) lines.Add(PickLine(unpicked));
        var nowhere = list.SelectMany(p => p.Datastores.Where(d => NeedsServer(d) && d.Server is null && ComesUp.UsersOf(p, d).Count > 0)).Select(d => d.Name).Distinct().ToList();
        if (nowhere.Count > 0) lines.Add($"Pick where {Join(nowhere)} {(nowhere.Count == 1 ? "goes" : "go")}.");
        return lines;
    }

    /// <summary>A Postgres made here (Copy it here or Start empty here): it goes on a Postgres server, picked on the review.</summary>
    public static bool NeedsServer(MoveDatastore d) => d.Kind is DatastoreKind.Postgres or DatastoreKind.MySql or DatastoreKind.Mongo && ChoiceOf(d) is DataChoice.Copy or DataChoice.Empty;

    /// <summary>
    /// The Postgres servers the review's Where lists: each one Gitberth can use, with its version and how many of its apps'
    /// databases it has. None when there's none yet, or they can't be listed now (A new Postgres server is then all there is).
    /// </summary>
    public async Task<IReadOnlyList<MoveServer>> ServersAsync(CancellationToken ct = default)
    {
        try
        {
            return await _steps.ServersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Listing the Postgres servers for Move in failed: {Why}", Masking.Text(ex.Message));
            return [];
        }
    }

    /// <summary>The MongoDB servers the review's Where lists for a MongoDB database: each one Gitberth can use. None when there's none yet.</summary>
    public async Task<IReadOnlyList<MoveServer>> MongoServersAsync(CancellationToken ct = default)
    {
        try
        {
            return await _steps.MongoServersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Listing the MongoDB servers for Move in failed: {Why}", Masking.Text(ex.Message));
            return [];
        }
    }

    /// <summary>The MySQL servers the review's Where lists for a MySQL database: each one Gitberth can use. None when there's none yet.</summary>
    public async Task<IReadOnlyList<MoveServer>> MySqlServersAsync(CancellationToken ct = default)
    {
        try
        {
            return await _steps.MySqlServersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Listing the MySQL servers for Move in failed: {Why}", Masking.Text(ex.Message));
            return [];
        }
    }

    /// <summary>
    /// A Postgres's version as the review shows it ("17.2"), asked of the database itself when its host didn't say, for the
    /// warning when the server picked for its copy is older: from a server here, as the copy itself would ask it. Null when it
    /// can't be told (no address to ask, no server to ask from, no answer).
    /// </summary>
    public async Task<string?> SourceVersionAsync(MoveDatastore d, CancellationToken ct = default)
    {
        if (d.Kind != DatastoreKind.Postgres || d.Url is not { Length: > 0 } url) return null;
        try
        {
            return await _steps.SourceVersionAsync(url, ct) is int version ? PostgresSql.VersionText(version) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation("Asking {Database} its version failed: {Why}", d.Name, Masking.Text(ex.Message));
            return null;
        }
    }

    // ---- Each app's code, read on the review: a database driver that only reaches its own host ----

    /// <summary>
    /// What an app's code says about how it reaches its database: the drivers its package.json names (its folder's, with
    /// the repo's own packages it uses) that only reach their own host's database, read from a shallow clone of its branch
    /// that's deleted after (<see cref="HostDrivers"/>). An app from an image, or whose repo isn't given, has none; one whose
    /// code can't be read says why, and names none.
    /// </summary>
    public async Task<AppCode> ReadCodeAsync(MoveService s, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(s.Code.RepoUrl)) return AppCode.None;
        try
        {
            return await _steps.CodeAsync(s.Code.RepoUrl.Trim(), Blank(s.Code.Branch), Blank(s.Code.Folder?.Trim('/')), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Reading the code of {App} failed: {Why}", s.Name, Masking.Text(ex.Message));
            return new AppCode([], ex is GitAppException ? ex.Message : Masking.Text(ex.Message));
        }
    }

    /// <summary>The code an app is built from, however its repo is written: the same key, the same code, read once.</summary>
    public static string? CodeKey(MoveService s) =>
        RepoKey(s.Code.RepoUrl) is { } repo ? $"{repo}\n{Blank(s.Code.Branch)}\n{Blank(s.Code.Folder?.Trim('/'))}" : null;

    // ---- Repository access: each repo read before the review, and again right before the move ----

    /// <summary>
    /// The repos a move reads: each ticked app's that's made from one, once however it's written (with .git, a / at the
    /// end), with the apps made from it. An app from an image has none, nor a scheduled job (it runs in another app's
    /// image), nor an app whose repo isn't given yet (the review asks for it).
    /// </summary>
    public static IReadOnlyList<MoveRepo> Repos(IEnumerable<MoveProject> projects)
    {
        var list = new List<MoveRepo>();
        foreach (var s in projects.SelectMany(p => p.Services).Where(s => s.Include && s.Role != ServiceRole.Cron && !string.IsNullOrWhiteSpace(s.Code.RepoUrl)))
        {
            var key = RepoKey(s.Code.RepoUrl)!;
            var at = list.FindIndex(r => r.Key == key);
            if (at < 0) list.Add(new MoveRepo(key, s.Code.RepoUrl!.Trim(), [s.Name]));
            else if (!list[at].Apps.Contains(s.Name)) list[at] = list[at] with { Apps = [.. list[at].Apps, s.Name] };
        }
        return list;
    }

    /// <summary>
    /// Whether Gitberth can read each repo, as making an app from it reads it (GitAppFactory: the URL taken as a
    /// repository's, then its branches listed with the sign-in saved for its host), each once. Nothing is made or saved.
    /// </summary>
    /// <param name="variables">Read the names of each readable repo's own variables on its host too (<see cref="RepoAccess.Variables"/>), for the review.</param>
    public async Task<IReadOnlyList<RepoAccess>> CheckReposAsync(IEnumerable<string> urls, CancellationToken ct = default, bool variables = false)
    {
        var read = new List<RepoAccess>();
        foreach (var url in urls.Select(u => u.Trim()).Where(u => u.Length > 0).DistinctBy(u => RepoKey(u)))
            read.Add(await ReadAsync(url, null, ct, variables));
        return read;
    }

    /// <summary>
    /// A token typed on the review for GitHub or Gitberth's GitLab: tried first on each of the repos given that are on that
    /// host (as making their apps will read them), then saved as Settings saves it (GitTokens) once it reads every one. One
    /// that reads none of them, or only some, is refused with which and why, and nothing is saved.
    /// </summary>
    public async Task<TokenTried> SaveTokenAsync(GitHost host, string token, IReadOnlyList<RepoAccess> repos, CancellationToken ct = default)
    {
        if (host is not (GitHost.GitHub or GitHost.GitLab)) throw new ArgumentException("Only a GitHub or GitLab token is saved here.", nameof(host));
        var typed = token.Trim();
        if (typed.Length == 0) return new TokenTried(false, $"Paste the {GitHostWords.Name(host)} token first.");
        var tried = new List<RepoAccess>();
        foreach (var repo in repos.Where(r => r.Host == host)) tried.Add(await ReadAsync(repo.Url, typed, ct));
        var cant = tried.Where(t => !t.Ok).ToList();
        if (cant.Count > 0) return new TokenTried(false, Refused(host, tried.Where(t => t.Ok).ToList(), cant));
        // Gitberth keeps one token per host, so a new one takes the saved one's place: it must still read every repo the
        // apps here deploy from, or saving it cuts them off. Only a repo the saved token reads counts (one it can't read is
        // cut off already, and isn't this token's to fix).
        var cutOff = new List<RepoAccess>();
        foreach (var url in (await _steps.DeployedReposAsync(host, ct)).Where(u => tried.All(t => RepoKey(t.Url) != RepoKey(u))))
        {
            if ((await ReadAsync(url, typed, ct)).Ok) continue;
            if (await ReadAsync(url, null, ct) is { Ok: true } now) cutOff.Add(now);
        }
        if (cutOff.Count > 0) return new TokenTried(false, CutsOff(host, cutOff, tried));
        try
        {
            return await _steps.SaveTokenAsync(host, typed, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Saving the {Host} token failed: {Why}", GitHostWords.Name(host), Masking.Text(ex.Message));
            return new TokenTried(false, $"{Masking.Text(ex.Message).TrimEnd('.')}. Nothing was saved.");
        }
    }

    // A repo read as making its app reads it (with a token typed, when there's one): which repo it is, or why it can't be read;
    // with variables, the names of its own variables on its host too (none when they can't be read: nothing to say then).
    private async Task<RepoAccess> ReadAsync(string url, string? token, CancellationToken ct, bool variables = false)
    {
        try
        {
            var repo = await _steps.ReadRepoAsync(url, token, ct);
            if (!variables) return new RepoAccess(url, repo.FullName, repo.Host);
            IReadOnlyList<string> names;
            try
            {
                names = await _steps.RepoVariablesAsync(repo, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation("Reading {Repo}'s variables failed: {Why}", repo.FullName, Masking.Text(ex.Message));
                names = [];
            }
            return new RepoAccess(url, repo.FullName, repo.Host) { Variables = names };
        }
        catch (GitException ex)
        {
            return new RepoAccess(url, ex.Repo?.FullName ?? Masking.Text(url), ex.Repo?.Host, Masking.Text(ex.Message), ex.Refusal, ex.HadToken);
        }
        catch (GitAppException ex)
        {
            return new RepoAccess(url, Masking.Text(url), null, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Reading {Url} failed: {Why}", Masking.Text(url), Masking.Text(ex.Message));
            return new RepoAccess(url, Masking.Text(url), null, Masking.Text(ex.Message));
        }
    }

    // Why a token that reads the move's repos still isn't saved: it can't read repos the apps here deploy from, which the
    // saved token reads, and it would take that token's place.
    private static string CutsOff(GitHost host, IReadOnlyList<RepoAccess> cutOff, IReadOnlyList<RepoAccess> moving)
    {
        var one = cutOff.Count == 1;
        var names = Join(cutOff.Select(c => c.Name).ToList());
        var hostName = GitHostWords.Name(host);
        var fix = host == GitHost.GitLab
            ? $"use a token whose user is a member of {(one ? "it" : "them")} too"
            : $"add {(one ? "it" : "them")} to this token under Repository access (step 2)";
        return $"This token can't read {names}, which {(one ? "an app" : "apps")} here {(one ? "deploys" : "deploy")} from: Gitberth keeps one {hostName} " +
               $"token, so saving this one would cut {(one ? "it" : "them")} off. Either {fix}, or give the token saved now access to " +
               $"{Join(moving.Select(m => m.Name).ToList())} on {hostName} and press Check again. Nothing was saved.";
    }

    // Why a token typed isn't saved: its host turned it away, or which repos it can't read (and which it can), or what kept
    // Gitberth from asking.
    private static string Refused(GitHost host, IReadOnlyList<RepoAccess> read, IReadOnlyList<RepoAccess> cant)
    {
        var denied = cant.Where(c => c.Refusal is not null).ToList();
        var said = new List<string>();
        if (read.Count == 0 && denied.Any(c => c.Refusal == RepoRefusal.SignInRefused))
            said.Add(host == GitHost.GitLab ? "GitLab turned this token away: it's wrong or expired, or it hasn't the read_repository scope."
                : "GitHub turned this token away: it's wrong, expired or revoked.");
        else if (denied.Count > 0)
        {
            var names = Join(denied.Select(c => c.Name).ToList());
            var one = denied.Count == 1;
            if (read.Count == 0)
                said.Add(host == GitHost.GitLab
                    ? $"This token can't read {names}: its user must be a member of {(one ? "it" : "each")}."
                    : $"This token can't read {names}: pick {(one ? "it" : "them")} under Repository access (step 2), with Contents set to Read-only (step 3).");
            else
                said.Add($"This token reads {Join(read.Select(r => r.Name).ToList())}, but {names} {(one ? "is" : "are")} still missing from it: "
                    + (host == GitHost.GitLab ? $"its user must be a member of {(one ? "it" : "each")} too." : $"add {(one ? "it" : "them")} under Repository access (step 2)."));
        }
        said.AddRange(cant.Where(c => c.Refusal is null && c.Why is not null).Select(c => c.Why!).Distinct());
        said.Add("Nothing was saved.");
        return string.Join(" ", said);
    }

    // ---- The plan: every step, in the order it runs ----

    private sealed class ProjectRun(MoveProject project)
    {
        public MoveProject Project { get; } = project;
        public List<MoveStep> All { get; } = [];
        public MoveStep? Shared { get; set; }
        public Dictionary<string, MoveStep> Apps { get; } = new(StringComparer.Ordinal);
        public List<(MoveService Service, MoveSchedule Schedule, MoveStep Step)> Crons { get; } = [];
        public Dictionary<string, MoveStep> Releases { get; } = new(StringComparer.Ordinal);
        public List<(MoveService Service, MoveSchedule Schedule, MoveStep Step)> Schedules { get; } = [];
        /// <summary>The step that sets up A new Postgres server, when a database of the project goes on one.</summary>
        public MoveStep? NewServer { get; set; }
        /// <summary>The move's one new Postgres server, set up when the first database that goes on it needs it (shared by every project's run).</summary>
        public Lazy<Task<ServerMade>>? ServerSetUp { get; set; }
        /// <summary>The step that sets up A new MySQL server, when a MySQL database of the project goes on one.</summary>
        public MoveStep? NewMySqlServer { get; set; }
        /// <summary>The move's one new MySQL server, set up when the first MySQL database that goes on it needs it.</summary>
        public Lazy<Task<ServerMade>>? MySqlSetUp { get; set; }
        /// <summary>The step that sets up A new MongoDB server, when a MongoDB database of the project goes on one.</summary>
        public MoveStep? NewMongoServer { get; set; }
        /// <summary>The move's one new MongoDB server, set up when the first MongoDB database that goes on it needs it.</summary>
        public Lazy<Task<ServerMade>>? MongoSetUp { get; set; }
        public List<(MoveDatastore Store, MoveStep Made, MoveStep? Copy)> Databases { get; } = [];
        public MoveStep? PrivateNames { get; set; }
        public List<(MoveService Service, MoveDomain Domain, MoveStep Step)> Domains { get; } = [];
        public Dictionary<string, MoveStep> Deploys { get; } = new(StringComparer.Ordinal);

        // What came of it.
        public Dictionary<string, MadeApp> Made { get; } = new(StringComparer.Ordinal);
        /// <summary>The datastores (by key) whose apps aren't deployed yet, with why: their data didn't all copy, or they weren't made.</summary>
        public Dictionary<string, string> Held { get; } = new(StringComparer.Ordinal);
        /// <summary>The first deploys queued (and the image apps started), each followed until its app answers once every project's are.</summary>
        public List<Followed> Following { get; } = [];

        public MoveStep Add(string text, string? service = null)
        {
            var step = new MoveStep(Project.Name, text, service);
            All.Add(step);
            return step;
        }
    }

    private static ProjectRun Plan(MoveProject p)
    {
        var run = new ProjectRun(p);
        var services = p.Services.Where(s => s.Include).ToList();
        var apps = services.Where(s => s.Role != ServiceRole.Cron).ToList();
        if (p.Shared.Any(v => Shares(p, v))) run.Shared = run.Add($"Shared variables: {SharedNames(p.Shared.Where(v => Shares(p, v)).ToList())}");
        foreach (var s in apps) run.Apps[s.Key] = run.Add($"Make {s.Name} ({RoleWord(s.Role)})", s.Key);
        foreach (var s in services.Where(s => s.Role == ServiceRole.Cron))
        {
            if (s.Schedules.Count == 0) run.Crons.Add((s, new MoveSchedule(s.Name, "", ""), run.Add($"Schedule {s.Name}", s.Key)));
            foreach (var schedule in s.Schedules) run.Crons.Add((s, schedule, run.Add($"Schedule {schedule.Name}", s.Key)));
        }
        foreach (var s in apps.Where(s => !string.IsNullOrWhiteSpace(s.ReleaseCommand))) run.Releases[s.Key] = run.Add($"Release command of {s.Name}", s.Key);
        foreach (var s in apps)
            foreach (var schedule in s.Schedules)
                run.Schedules.Add((s, schedule, run.Add($"Schedule {schedule.Name} on {s.Name}", s.Key)));
        if (p.Datastores.Any(d => d.Kind == DatastoreKind.Postgres && NeedsServer(d) && d.Server == MoveDatastore.NewServer && Users(p, apps, d).Count > 0))
            run.NewServer = run.Add("Set up a new Postgres server");
        if (p.Datastores.Any(d => d.Kind == DatastoreKind.MySql && NeedsServer(d) && d.Server == MoveDatastore.NewServer && Users(p, apps, d).Count > 0))
            run.NewMySqlServer = run.Add("Set up a new MySQL server");
        if (p.Datastores.Any(d => d.Kind == DatastoreKind.Mongo && NeedsServer(d) && d.Server == MoveDatastore.NewServer && Users(p, apps, d).Count > 0))
            run.NewMongoServer = run.Add("Set up a new MongoDB server");
        foreach (var store in p.Datastores)
        {
            var made = run.Add($"Database {store.Name} ({KindWord(store.Kind)})");
            var copy = Makes(store) && store.Kind is DatastoreKind.Postgres or DatastoreKind.MySql or DatastoreKind.Mongo && ChoiceOf(store) == DataChoice.Copy ? run.Add($"Copy the data of {store.Name}") : null;
            run.Databases.Add((store, made, copy));
        }
        if (apps.Any(s => s.PrivateHosts.Count > 0 && apps.Any(o => o.Variables.Any(v => v.Include && v.PointsAt == s.Key))))
            run.PrivateNames = run.Add("Private names");
        // A worker answers no web requests, and a private web app only other apps': neither has a domain.
        foreach (var s in apps.Where(s => s.Role is not (ServiceRole.Worker or ServiceRole.Private)))
            foreach (var d in s.Domains.Where(d => d.Include))
                run.Domains.Add((s, d, run.Add(d.RedirectTo is { } to ? $"{d.Hostname} redirects to {to}" : $"Add {d.Hostname} to {s.Name}", s.Key)));
        foreach (var s in apps) run.Deploys[s.Key] = run.Add(ImageOf(s) is null ? $"First deploy of {s.Name}" : $"First start of {s.Name}", s.Key);
        return run;
    }

    // ---- The move ----

    private async Task MoveAsync(MoveJob job, ProjectRun run)
    {
        var p = run.Project;
        var at = DateTime.UtcNow;
        var ct = CancellationToken.None;
        var services = p.Services.Where(s => s.Include).ToList();
        var apps = services.Where(s => s.Role != ServiceRole.Cron).ToList();

        // 1. Shared variables: Settings › Shared variables, picked by the apps that used them. One that's there already goes
        // on each of those apps as its own instead. One that holds a database's address that moves here isn't shared: each
        // app that used it gets the new address as its own (step 5).
        var shared = new List<(MoveVariable Variable, int Id)>();
        var ownCopies = new List<MoveVariable>();
        if (run.Shared is { } sharedStep)
        {
            job.Set(sharedStep, MoveStepState.Running);
            var why = new List<string>();
            foreach (var v in p.Shared.Where(v => Shares(p, v)))
            {
                try
                {
                    shared.Add((v, await _steps.SaveSharedAsync(new SharedEdit(null, v.Key, v.Value ?? "", v.Secret, v.BuildTime, v.Scope, EveryApp: false), ct)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ownCopies.Add(v);
                    why.Add($"{v.Key} went on each app as its own ({Masking.Text(ex.Message).TrimEnd('.')}).");
                }
            }
            var added = shared.Count == 0 ? "None was added to Settings › Shared variables." : $"Added {Join(shared.Select(s => s.Variable.Key).ToList())} to Settings › Shared variables.";
            job.Set(sharedStep, MoveStepState.Done, string.Join(" ", [added, .. why]));
        }
        foreach (var v in p.Shared.Where(v => v.Include && !Usable(v) && !BoundToMovedStore(p, null, v)))
            job.Left(p.Name, $"{p.Name}: the shared variable {v.Key} wasn't brought over ({MovedFrom.HostName(p.Host)} never shows its value): add it in Settings › Shared variables.");

        // 2. Each service's app, made without its first deploy (that's last, after its data is copied): from its repo, or
        // from the image it ran, as New app › Registry image makes one (created, and started last).
        foreach (var s in apps)
        {
            var step = run.Apps[s.Key];
            job.Set(step, MoveStepState.Running);
            var image = ImageOf(s);
            if (image is null && (s.Code.NeedsRepo || string.IsNullOrWhiteSpace(s.Code.RepoUrl)))
            {
                var because = $"{MovedFrom.HostName(p.Host)} didn't say where its code is, and no repo was given on the review.";
                job.Set(step, MoveStepState.Failed, because);
                job.Left(p.Name, $"{p.Name}: {s.Name} wasn't made. {because}");
                continue;
            }
            // An environment's own values go with it, once the app and its environments are made.
            var variables = s.Variables.Where(v => Usable(v) && !BoundToMovedStore(p, s, v) && v.Scope != EnvScope.Environment).Select(Own).ToList();
            // A shared one that couldn't be shared, as the app's own: its own value of the name wins, as it would have.
            foreach (var v in ownCopies.Where(v => Uses(v, s) && !variables.Any(o => o.Key == v.Key && o.Scope == v.Scope))) variables.Add(Own(v));
            var from = new MovedFrom(p.Host, p.Name, s.Name == p.Name ? null : s.Name, at);
            try
            {
                MadeApp made;
                StringBuilder detail;
                if (image is not null)
                {
                    var built = await _steps.CreateImageAppAsync(ServiceImageOf(s, image, variables), from, ct);
                    made = new MadeApp(built.AppId, built.Name, built.Key, built.Slug, FromImage: true);
                    detail = new StringBuilder($"Made {made.Name} from the image {image}: it starts last, once its databases are there.");
                }
                else
                {
                    var built = await _steps.CreateAppAsync(new GitAppRequest
                    {
                        Name = s.Name, Url = s.Code.RepoUrl, Branch = Blank(s.Code.Branch), Subdirectory = Blank(s.Code.Folder?.Trim('/')),
                        UseCompose = false, Variables = variables, Build = s.Build.Normalized() is { IsEmpty: false } build ? build : null,
                        Deploy = false, Web = s.Role != ServiceRole.Worker, Port = s.Port, HealthPath = s.Role == ServiceRole.Worker ? null : s.HealthPath, AutoDeploy = s.AutoDeploy,
                        WatchPaths = s.WatchPaths, IgnoredPaths = s.IgnoredPaths, MemoryMb = s.MemoryMb, Cpus = s.Cpus,
                        Volumes = VolumesOf(s.Volumes),
                        MovedFrom = from,
                    }, ct);
                    made = new MadeApp(built.AppId, built.Name, built.Key, built.Slug, FromImage: false);
                    detail = new StringBuilder($"Made {made.Name}: {built.Detection.Title}.");
                    foreach (var note in built.Notes) detail.Append(' ').Append(note);
                }
                run.Made[s.Key] = made;
                var key = made.Key ?? $"gb-{made.Slug}";
                if (s.Volumes.Count > 0)
                {
                    detail.Append($" Its {(s.Volumes.Count == 1 ? "volume starts" : "volumes start")} empty.");
                    job.Left(p.Name, $"{p.Name}: {made.Name}'s {Join(s.Volumes.Select(v => v.MountPath).ToList())} start{(s.Volumes.Count == 1 ? "s" : "")} empty: copy their files in with its Files tab.");
                }
                // Its environments that last (staging…), each with its branch and its own variables: a Git app's only.
                if (!made.FromImage && (s.Environments.Count > 0 || s.Variables.Any(v => v.Include && v.Scope == EnvScope.Environment)))
                {
                    var own = s.Variables.Where(v => Usable(v) && v.Scope == EnvScope.Environment).ToList();
                    foreach (var left in await _steps.AddEnvironmentsAsync(made.AppId, s.Environments, own, ct)) job.Left(p.Name, $"{p.Name}: {left}.");
                    if (s.Environments.Count > 0)
                        detail.Append($" With its {(s.Environments.Count == 1 ? "environment" : "environments")} {Join(s.Environments.Select(e => e.Name).ToList())}.");
                }
                job.Set(step, MoveStepState.Done, detail.ToString(), key);
                job.Made(new MovedApp(p.Name, made.Name, key));
                // A value the host never shows, that nobody typed: left for the app's Environment tab, now that there's one.
                foreach (var v in s.Variables.Where(v => v.Include && !Usable(v) && !BoundToMovedStore(p, s, v)))
                    job.Left(p.Name, $"{p.Name}: {v.Key} of {s.Name} wasn't brought over ({MovedFrom.HostName(p.Host)} never shows its value): add it on {s.Name}'s Environment tab.");
                foreach (var (variable, id) in shared.Where(x => Uses(x.Variable, s)))
                {
                    try
                    {
                        await _steps.PickSharedAsync(key, id, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        job.Left(p.Name, $"{p.Name}: {made.Name} doesn't use the shared {variable.Key} yet ({Masking.Text(ex.Message).TrimEnd('.')}): pick it on its Environment tab.");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var why = Said(ex);
                _logger.LogWarning("Moving in {Service} of {Project} failed: {Why}", s.Name, p.Name, why);
                job.Set(step, MoveStepState.Failed, why);
                var source = image is null ? "New app › Git repository" : "New app › Registry image";
                // A refusal that says what to do already (a registry's sign-in) is left for the owner as it is.
                job.Left(p.Name, why.Contains(source, StringComparison.Ordinal)
                    ? $"{p.Name}: {s.Name} wasn't made: {why}"
                    : $"{p.Name}: {s.Name} wasn't made ({why.TrimEnd('.')}). Make it with {source}.");
            }
        }

        // Cron services: a scheduled command of the app with the same repo, branch and folder, in a new container of its image.
        foreach (var (s, schedule, step) in run.Crons)
        {
            job.Set(step, MoveStepState.Running);
            var sibling = apps.FirstOrDefault(o => run.Made.ContainsKey(o.Key) && SameCode(o.Code, s.Code));
            if (sibling is null)
            {
                const string none = "No app of the project here builds its code (the same repo, branch and folder)";
                job.Set(step, MoveStepState.Skipped, none + ".");
                job.Left(p.Name, $"{p.Name}: {s.Name} runs on a schedule, and {char.ToLowerInvariant(none[0])}{none[1..]}: add it as a scheduled command of the app that should run it.");
                continue;
            }
            var command = schedule.Command is { Length: > 0 } c ? c : s.Build.StartCommand;
            if (schedule.Cron.Length == 0 || command is not { Length: > 0 })
            {
                job.Set(step, MoveStepState.Skipped, $"{MovedFrom.HostName(p.Host)} gave no schedule or command for it.");
                job.Left(p.Name, $"{p.Name}: {s.Name} runs on a schedule: add it as a scheduled command of {run.Made[sibling.Key].Name}.");
                continue;
            }
            await ScheduleAsync(job, run, step, run.Made[sibling.Key], schedule with { Command = command });
        }

        // 3. Release commands (Heroku's release phase, Render's and Railway's pre-deploy, Fly's release_command).
        foreach (var (key, step) in run.Releases)
        {
            if (!run.Made.TryGetValue(key, out var made))
            {
                job.Set(step, MoveStepState.Skipped, NotMade(apps, key));
                continue;
            }
            job.Set(step, MoveStepState.Running);
            var s = apps.First(o => o.Key == key);
            var saved = await Guard(() => _steps.SaveReleaseAsync(made.Key ?? $"gb-{made.Slug}", s.ReleaseCommand!.Trim(), ct), why => new ReleaseSaved(false, why));
            if (saved.Ok) job.Set(step, MoveStepState.Done, $"{Masking.Text(s.ReleaseCommand!.Trim())} runs before each new version takes over.", made.Key);
            else
            {
                job.Set(step, MoveStepState.Failed, saved.Message);
                job.Left(p.Name, $"{p.Name}: set {made.Name}'s release command on its Settings tab ({saved.Message.TrimEnd('.')}).");
            }
        }

        // 4. Schedules of the apps themselves.
        foreach (var (s, schedule, step) in run.Schedules)
        {
            if (!run.Made.TryGetValue(s.Key, out var made))
            {
                job.Set(step, MoveStepState.Skipped, NotMade(apps, s.Key));
                continue;
            }
            job.Set(step, MoveStepState.Running);
            await ScheduleAsync(job, run, step, made, schedule);
        }

        // 5. Databases: a Postgres or Redis of the first app that used it, under the variable it used, on the server picked
        // (a new one set up first when that's what was picked); the new address in every other variable that held the old one
        // or a part of it, in each scope; then the data. One kept where it is changes nothing: its apps' variables still
        // point at it.
        foreach (var (store, madeStep, copyStep) in run.Databases)
            await DatabaseAsync(job, run, apps, store, madeStep, copyStep);
        if (run.NewServer is { State: MoveStepState.Waiting } unneeded)
            job.Set(unneeded, MoveStepState.Skipped, "Not needed in the end: none of the apps whose databases would go on it was made.");

        // 6. Private names: a variable that reached another service by its host's private name reaches its app here.
        if (run.PrivateNames is { } names) await PrivateNamesAsync(job, run, apps, names);

        // 7. Domains: added to their apps, their DNS left where it is until the owner's Point it here.
        if (run.Domains.Count > 0) await DomainsAsync(job, run, apps);

        // 8. Each app's first deploy, after its data (a release command may migrate it).
        foreach (var (key, step) in run.Deploys)
        {
            if (!run.Made.TryGetValue(key, out var made))
            {
                job.Set(step, MoveStepState.Skipped, NotMade(apps, key));
                continue;
            }
            // Held back while a database it uses isn't ready: its data didn't all copy, or it wasn't made.
            if (StoresOf(p, apps.First(s => s.Key == key)).FirstOrDefault(d => run.Held.ContainsKey(d.Key)) is { } held)
            {
                var why = run.Held[held.Key];
                job.Set(step, MoveStepState.Skipped, made.FromImage ? why.Replace("Not deployed:", "Not started:", StringComparison.Ordinal).Replace("then deploy.", "then start it.", StringComparison.Ordinal) : why, made.Key);
                continue;
            }
            job.Set(step, MoveStepState.Running);
            // An image's app was only created: its first start (with its checks) is its first deploy.
            if (made.FromImage)
            {
                var refused = await Guard(() => _steps.StartAsync(made.AppId, ct), r => r);
                if (refused is null)
                {
                    job.Set(step, MoveStepState.Running, $"Started: waiting for {made.Name} to answer.", made.Key);
                    run.Following.Add(new Followed(step, made, null, apps.First(s => s.Key == key)));
                }
                else
                {
                    job.Set(step, MoveStepState.Failed, refused, made.Key);
                    job.Left(p.Name, $"{p.Name}: start {made.Name} from its page ({refused.TrimEnd('.')}).");
                }
                continue;
            }
            try
            {
                var deployment = await _steps.DeployAsync(made.AppId, ct);
                job.Set(step, MoveStepState.Running, Progress(made, deployment, DeployStatus.Queued), made.Key, LogLink(made, deployment));
                run.Following.Add(new Followed(step, made, deployment, apps.First(s => s.Key == key)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                job.Set(step, MoveStepState.Failed, Said(ex), made.Key);
                job.Left(p.Name, $"{p.Name}: deploy {made.Name} from its page ({Said(ex).TrimEnd('.')}).");
            }
        }

        // A project that made none of its apps wasn't moved in: why is said first at the end, and nothing of it is left to finish.
        var unmoved = Unmoved(run);
        if (unmoved is not null) job.NotMovedIn(p.Name, unmoved);
        Audited(job, run, unmoved);
    }

    /// <summary>
    /// Why a project wasn't moved in: it made none of its apps (or, with only scheduled jobs, scheduled none), in what each
    /// app's step said; null when it made one, or had nothing to make.
    /// </summary>
    private static string? Unmoved(ProjectRun run)
    {
        if (run.Made.Count > 0) return null;
        var tried = (run.Apps.Count > 0 ? run.Apps.Values : run.Crons.Select(c => c.Step)).Where(s => s.State != MoveStepState.Done).ToList();
        if (tried.Count == 0) return null;
        var said = tried.Select(s => (Name: run.Project.Services.FirstOrDefault(x => x.Key == s.Service)?.Name ?? run.Project.Name,
            Why: s.Detail is { Length: > 0 } detail ? detail.Trim() : "It wasn't made.")).ToList();
        // One reason for them all is said once; else each app's own, by its name.
        return said.Select(x => x.Why).Distinct().Count() == 1 ? said[0].Why : string.Join(" ", said.Select(x => $"{x.Name}: {x.Why}"));
    }

    // ---- The first deploys, followed until each app answers ----

    // The sites address a moved web app gets once it answers; null when Sites has no domain here, or when it couldn't be
    // given (then a line says how to give one on the app's page).
    private async Task<string?> SitesAddressAsync(MoveJob job, MoveProject p, MadeApp made)
    {
        try
        {
            return await _steps.SitesAddressAsync(made.AppId, made.Name, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            job.Left(p.Name, $"{p.Name}: {made.Name} came up, but Gitberth couldn't give it a sites address ({Said(ex).TrimEnd('.')}): give it one with its page's Site name card.");
            return null;
        }
    }

    /// <summary>
    /// A web app that didn't come up gets its sites address all the same, so fixing it and deploying again makes it public
    /// with nothing more to do: the sentence its line ends with ("" for a worker or a private app, or when Sites has no
    /// domain here), and the line to add after it when the address couldn't be given.
    /// </summary>
    private async Task<(string Then, string? NoSite)> PublicOnceUpAsync(MoveProject p, MadeApp made, MoveService? service)
    {
        if (service is not { Role: ServiceRole.Web or ServiceRole.Static }) return ("", null);
        try
        {
            var site = await _steps.SitesAddressAsync(made.AppId, made.Name, CancellationToken.None);
            var domain = service.Domains.FirstOrDefault(d => d.Include && d.RedirectTo is null)?.Hostname;
            return (site is null ? "" : $" It's public at {site} once it answers{(domain is null ? "" : $", until you point {domain} here")}.", null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ("", $"{p.Name}: Gitberth couldn't give {made.Name} a sites address ({Said(ex).TrimEnd('.')}): give it one with its page's Site name card.");
        }
    }

    /// <summary>An app whose first deploy was queued (or that was started from its image: no deploy), followed until it answers.</summary>
    private sealed record Followed(MoveStep Step, MadeApp Made, int? Deployment, MoveService? Service = null);

    /// <summary>
    /// Follows an app's first deploy until it ends (at most <see cref="DeployWait"/>), then asks the app until it answers (at
    /// most <see cref="AnswerWait"/>): its step says where it came up ("inkwell came up on http://192.168.1.10:3001"), or
    /// why it didn't, with a link to the deploy's log or the app's logs, and what's left says how to finish.
    /// </summary>
    private async Task FollowAsync(MoveJob job, ProjectRun run, Followed f)
    {
        var (step, made, p) = (f.Step, f.Made, run.Project);
        try
        {
            if (f.Deployment is int id)
            {
                var until = DateTime.UtcNow + DeployWait;
                var said = DeployStatus.Queued;
                DeployNow? now;
                while (true)
                {
                    now = await _steps.DeploymentAsync(id, CancellationToken.None);
                    if (now is not { Active: true }) break;
                    if (now.Status != said)
                    {
                        said = now.Status;
                        job.Set(step, MoveStepState.Running, Progress(made, id, said), made.Key, LogLink(made, id));
                    }
                    if (DateTime.UtcNow >= until)
                    {
                        job.Set(step, MoveStepState.Failed, $"Deploy #{N(id)} was still going after {Took(DeployWait)}, so the move stopped waiting for it: its log says how it's getting on.",
                            made.Key, LogLink(made, id, "its log"));
                        var (later, noSite) = await PublicOnceUpAsync(p, made, f.Service);
                        job.Left(p.Name, $"{p.Name}: {made.Name}'s first deploy (#{N(id)}) was still going when the move ended: check that it came up, on its page.{later}");
                        if (noSite is not null) job.Left(p.Name, noSite);
                        return;
                    }
                    await Task.Delay(PollEvery);
                }
                if (now is not { Status: DeployStatus.Succeeded })
                {
                    var why = DeployFailed(now, id);
                    job.Set(step, MoveStepState.Failed, $"{made.Name} didn't come up: {why}. Its log says why.", made.Key, LogLink(made, id, "Its log"));
                    var (later, noSite) = await PublicOnceUpAsync(p, made, f.Service);
                    job.Left(p.Name, $"{p.Name}: {made.Name} didn't come up ({why}): deploy #{N(id)}'s log, on its page, says why. Fix it there, then deploy again.{later}");
                    if (noSite is not null) job.Left(p.Name, noSite);
                    return;
                }
                job.Set(step, MoveStepState.Running, $"Deploy #{N(id)} is done: waiting for {made.Name} to answer.", made.Key, LogLink(made, id));
            }
            var deadline = DateTime.UtcNow + AnswerWait;
            AppAnswer answer;
            while (true)
            {
                answer = await _steps.AnswerAsync(made.AppId, job.BaseUri, CancellationToken.None);
                if (answer.Up || DateTime.UtcNow >= deadline) break;
                await Task.Delay(PollEvery);
            }
            if (answer.Up)
            {
                // A web app that answers on the LAN gets a sites address too (the owner: an app gets the sites address "until
                // they have a real domain"): public at once, while its own domain still points at the old host.
                var site = answer is { Address: not null, Inside: false } && f.Service is { Role: not (ServiceRole.Worker or ServiceRole.Private) }
                    ? await SitesAddressAsync(job, p, made) : null;
                var domain = f.Service?.Domains.FirstOrDefault(d => d.Include && d.RedirectTo is null)?.Hostname;
                job.Set(step, MoveStepState.Done, answer switch
                {
                    { Address: null } => $"{made.Name} is running: a worker has no address to open.",
                    { Inside: true } => $"{made.Name} came up: Gitberth's other apps reach it at {answer.Address}.",
                    _ when site is not null => $"{made.Name} came up on {answer.Address}, and is public at {site}{(domain is null ? "" : $" until you point {domain} here")}.",
                    _ => $"{made.Name} came up on {answer.Address}.",
                }, made.Key, site is not null ? new MoveLink(site, site, External: true)
                    : answer is { Address: { } address, Inside: false } ? new MoveLink(address, address, External: true) : null);
                return;
            }
            var where = answer.Address ?? made.Name;
            var problem = answer.Problem ?? "no answer";
            job.Set(step, MoveStepState.Failed, $"{made.Name} started, but {where} didn't answer within {Took(AnswerWait)} ({problem}). Its logs say why.", made.Key,
                new MoveLink("Its logs", $"apps/{Uri.EscapeDataString(KeyOf(made))}/logs"));
            // As for one that answers: only an app with an address on the LAN, never one Gitberth's apps reach only inside.
            var (then, none) = answer is { Address: not null, Inside: false } ? await PublicOnceUpAsync(p, made, f.Service) : ("", null);
            job.Left(p.Name, $"{p.Name}: {made.Name} runs, but doesn't answer on {where} ({problem}): its Logs tab says why.{then}");
            if (none is not null) job.Left(p.Name, none);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Following the first deploy of {App} failed: {Why}", made.Name, Masking.Text(ex.Message));
            job.Set(step, MoveStepState.Failed, Said(ex), made.Key);
        }
    }

    // What a first deploy is doing, as its step says it while it runs; "Deploy #41" links its log.
    private static string Progress(MadeApp made, int id, DeployStatus status) => status switch
    {
        DeployStatus.Queued => $"Deploy #{N(id)} is queued: it builds once the builds before it are done.",
        DeployStatus.Cloning => $"Deploy #{N(id)} is fetching {made.Name}'s code.",
        DeployStatus.Building => $"Deploy #{N(id)} is building {made.Name}.",
        _ => $"Deploy #{N(id)} is starting {made.Name} and checking that it stays up.",
    };

    // Why a first deploy didn't end well: how it ended, with its error's first sentence.
    private static string DeployFailed(DeployNow? now, int id) => now switch
    {
        null => $"deploy #{N(id)} isn't there any more",
        { Status: DeployStatus.Cancelled } => $"deploy #{N(id)} was cancelled",
        { Status: DeployStatus.Skipped } => $"deploy #{N(id)} was skipped",
        { Error: { Length: > 0 } error } => $"deploy #{N(id)} failed ({FirstSentence(Masking.Text(error))})",
        _ => $"deploy #{N(id)} failed",
    };

    // "The image build failed" of "The image build failed; the log above shows why.": what it says before it explains.
    private static string FirstSentence(string text)
    {
        var end = text.IndexOfAny(['.', ';', '\n']);
        return (end < 0 ? text : text[..end]).Trim();
    }

    /// <summary>
    /// Where an app that runs is said to be, and where Gitberth asks whether it answers: shown at its web port's LAN address
    /// as its page shows it (an app on a server, its own address there), else (a private web app) by its name on Gitberth's
    /// network; asked as the deploy's own checks ask, by its name from inside a container, else at its LAN address or its
    /// host port, at its health path or its root. Null to ask: nowhere Gitberth reaches it from. A port that never speaks
    /// HTTP (<see cref="AddressBook.NotWeb"/>: Redis's, Postgres's, an MQTT broker's) is only connected to (<c>Http</c>
    /// false). The app has a web port.
    /// </summary>
    internal static (string Shown, string? Asked, bool Inside, bool Http) AnswerAt(AppDefinition app, AppAddresses addresses, bool runningInContainer)
    {
        var web = PortRules.WebOf(app.Ports)!;
        var http = !AddressBook.NotWeb.Contains(web.ContainerPort);
        var port = web.ContainerPort.ToString(CultureInfo.InvariantCulture);
        var lan = (app.OnServer ? addresses.Addresses.Where(a => a.Kind == AddressKind.OwnLan) : addresses.Lan)
            .FirstOrDefault(a => a.ContainerPort == web.ContainerPort && a.Protocol == "tcp" && a.Href is not null)?.Href?.TrimEnd('/');
        var asked = !app.OnServer && runningInContainer ? $"http://{app.ContainerName}:{port}"
            : lan ?? (!app.OnServer && web.HostPort is int hostPort ? $"http://localhost:{hostPort.ToString(CultureInfo.InvariantCulture)}" : null);
        return (lan ?? $"http://{app.NetworkName}:{port}", asked is null || !http ? asked : asked + Uptime.UptimeMonitor.PathOf(app.HealthCheckPath), lan is null, http);
    }

    // A deploy's page, where its log is.
    private static MoveLink LogLink(MadeApp made, int id, string? text = null) =>
        new(text ?? $"Deploy #{N(id)}", $"apps/{made.AppId.ToString(CultureInfo.InvariantCulture)}/deployments/{N(id)}");

    // "20 minutes", "3 minutes", "1 minute", "45 seconds".
    private static string Took(TimeSpan wait) => wait.TotalMinutes >= 1
        ? Count((int)wait.TotalMinutes, "minute")
        : Count((int)wait.TotalSeconds, "second");

    private static string N(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static string KeyOf(MadeApp made) => made.Key ?? $"gb-{made.Slug}";

    private async Task ScheduleAsync(MoveJob job, ProjectRun run, MoveStep step, MadeApp made, MoveSchedule schedule)
    {
        var p = run.Project;
        var name = schedule.Name.Trim() is { Length: > 0 } n ? (n.Length > 60 ? n[..60] : n) : "Scheduled command";
        var input = new JobInput(name, schedule.Cron.Trim(), schedule.Command.Trim(), CommandPlace.NewContainer, null, CommandJobs.DefaultMinutes);
        var added = await Guard(() => _steps.AddScheduleAsync(made.Key ?? $"gb-{made.Slug}", input, CancellationToken.None), why => new JobOutcome(false, why));
        if (!added.Ok)
        {
            job.Set(step, MoveStepState.Failed, added.Message);
            job.Left(p.Name, $"{p.Name}: add {name} as a scheduled command of {made.Name} ({added.Message.TrimEnd('.')}).");
            return;
        }
        var zone = _steps.ScheduleZone;
        var theirs = schedule.TimeZone is { Length: > 0 } tz ? tz : "UTC";
        job.Set(step, MoveStepState.Done, $"Runs {schedule.Cron.Trim()} in a new container of {made.Name}'s image.", made.Key);
        if (!string.Equals(zone, theirs, StringComparison.OrdinalIgnoreCase))
            job.Left(p.Name, $"{p.Name}: {name} runs at {schedule.Cron.Trim()} in Gitberth's time zone ({zone}); on {MovedFrom.HostName(p.Host)} it ran in {theirs}. Change its schedule if the hour matters.");
    }

    private async Task DatabaseAsync(MoveJob job, ProjectRun run, List<MoveService> apps, MoveDatastore store, MoveStep madeStep, MoveStep? copyStep)
    {
        var p = run.Project;
        var ct = CancellationToken.None;
        if (!Makes(store))
        {
            job.Set(madeStep, MoveStepState.Skipped, store.Kind is DatastoreKind.Postgres or DatastoreKind.Redis or DatastoreKind.Storage or DatastoreKind.MySql or DatastoreKind.Mongo
                ? "Kept where it is: its apps' variables still point at it."
                : $"Gitberth doesn't make {KindWord(store.Kind)} databases yet: kept where it is, and its apps' variables still point at it.");
            // A Postgres kept where Gitberth can't reach it: its data can come over later, from a dump of it.
            if (store is { Kind: DatastoreKind.Postgres or DatastoreKind.MySql or DatastoreKind.Mongo, Unreachable: { Length: > 0 } outOfReach }
                && Users(p, apps, store).Select(u => u.Service).FirstOrDefault(s => run.Made.ContainsKey(s.Key)) is { } user)
                job.Left(p.Name, $"{p.Name}: {store.Name} stays on {MovedFrom.HostName(p.Host)}, out of Gitberth's reach ({outOfReach.TrimEnd('.')}). To bring it over, add a {KindWord(store.Kind)} database on {run.Made[user.Key].Name}'s Databases, then copy its data later with Import data › Upload a dump on {run.Made[user.Key].Name}'s Databases.");
            return;
        }
        // The first app that used it gets it; the others get its address.
        var users = Users(p, apps, store);
        var owner = users.Select(u => u.Service).FirstOrDefault(s => run.Made.ContainsKey(s.Key));
        if (owner is null)
        {
            var why = users.Count == 0 ? "No app of the project used it." : "None of the apps that used it was made.";
            job.Set(madeStep, MoveStepState.Skipped, why);
            if (copyStep is not null) job.Set(copyStep, MoveStepState.Skipped, why);
            return;
        }
        var app = run.Made[owner.Key];
        var kind = DatabaseKindOf(store.Kind);
        // The variable Gitberth sets from it at every deploy, over any other value of that name: the first app's first whole
        // URL of it (DATABASE_URL stays DATABASE_URL), with what its old value asked of the connection, fixed for a server here.
        var variable = kind == DatabaseKind.Storage ? StorageServer.Variable
                       : users.FirstOrDefault(u => u.Service.Key == owner.Key && u.Part == DatastorePart.Url && !SetFromRedis(store, u.Variable)).Variable
                       ?? DatabaseService.DefaultVariable(kind);
        var options = kind == DatabaseKind.Postgres ? MovedUrls.PostgresQuery(OldValue(p, owner, variable, store)) : null;
        // Where it goes: the server picked, or the move's new one, set up first (Settings › Databases' default for none).
        string? server = null;
        if (kind == DatabaseKind.Postgres && store.Server == MoveDatastore.NewServer)
        {
            var setUp = await NewServerAsync(job, run);
            if (setUp.Container is null)
            {
                job.Set(madeStep, MoveStepState.Failed, $"The new Postgres server it goes on wasn't set up{(setUp.Problem is { Length: > 0 } problem ? $": {problem.TrimEnd('.')}" : "")}.", app.Key);
                if (copyStep is not null) job.Set(copyStep, MoveStepState.Skipped, "Its database wasn't made.");
                run.Held[store.Key] = $"Not deployed: {store.Name} wasn't made. Give {app.Name} its database on its Settings › Databases, then deploy.";
                return;
            }
            server = setUp.Container;
        }
        else if (kind == DatabaseKind.Postgres) server = Blank(store.Server);
        else if (kind == DatabaseKind.MySql && store.Server == MoveDatastore.NewServer)
        {
            var setUp = await NewMySqlServerAsync(job, run);
            if (setUp.Container is null)
            {
                job.Set(madeStep, MoveStepState.Failed, $"The new MySQL server it goes on wasn't set up{(setUp.Problem is { Length: > 0 } problem ? $": {problem.TrimEnd('.')}" : "")}.", app.Key);
                if (copyStep is not null) job.Set(copyStep, MoveStepState.Skipped, "Its database wasn't made.");
                run.Held[store.Key] = $"Not deployed: {store.Name} wasn't made. Give {app.Name} its database on its Settings › Databases, then deploy.";
                return;
            }
            server = setUp.Container;
        }
        else if (kind == DatabaseKind.MySql) server = Blank(store.Server);
        else if (kind == DatabaseKind.MongoDb && store.Server == MoveDatastore.NewServer)
        {
            var setUp = await NewMongoServerAsync(job, run);
            if (setUp.Container is null)
            {
                job.Set(madeStep, MoveStepState.Failed, $"The new MongoDB server it goes on wasn't set up{(setUp.Problem is { Length: > 0 } problem ? $": {problem.TrimEnd('.')}" : "")}.", app.Key);
                if (copyStep is not null) job.Set(copyStep, MoveStepState.Skipped, "Its database wasn't made.");
                run.Held[store.Key] = $"Not deployed: {store.Name} wasn't made. Give {app.Name} its database on its Settings › Databases, then deploy.";
                return;
            }
            server = setUp.Container;
        }
        else if (kind == DatabaseKind.MongoDb) server = Blank(store.Server);
        job.Set(madeStep, MoveStepState.Running);
        // A MongoDB here is named as the old one was when that's free, so code that names its database itself still finds it.
        var wanted = kind == DatabaseKind.MongoDb ? DatabaseUrls.ParseMongo(store.Url)?.Database : null;
        var done = await Guard(() => _steps.AddDatabaseAsync(KeyOf(app), new DatabaseRequest(kind, variable, server, options, wanted), ct), why => new DatabaseDone(false, why));
        if (!done.Ok || done.DatabaseId is null)
        {
            job.Set(madeStep, MoveStepState.Failed, done.Message, app.Key);
            if (copyStep is not null) job.Set(copyStep, MoveStepState.Skipped, "Its database wasn't made.");
            run.Held[store.Key] = $"Not deployed: {store.Name} wasn't made. Give {app.Name} its database on its Settings › Databases, then deploy.";
            job.Left(p.Name, $"{p.Name}: give {app.Name} a {KindWord(store.Kind)} database in its Settings › Databases ({done.Message.TrimEnd('.')}), then set {Join(users.Select(u => u.Variable).Distinct().ToList())} where it's used.");
            return;
        }
        // Every other variable that held its address or a part of it gets the new one's, in each scope it had: a URL with its
        // own query fixed for a server here, a part as it is. Gitberth's own variable isn't set on the app: Gitberth sets it
        // from the database at every deploy, so the app has one value of each name.
        var databaseId = done.DatabaseId.Value;
        // File storage: its S3 variables are Gitberth's at every deploy; the file store's own (BLOB_READ_WRITE_TOKEN) isn't set,
        // as its files stay where they were, and the app's code is to talk to S3 instead.
        if (kind == DatabaseKind.Storage)
        {
            job.Set(madeStep, MoveStepState.Done, $"{done.Message.Split(". ")[0].TrimEnd('.')}, in S3's variables of {app.Name} (S3_ENDPOINT, S3_BUCKET…).", app.Key);
            job.Left(p.Name, $"{p.Name}: {store.Name}'s files stay on {MovedFrom.HostName(p.Host)}: {app.Name} has file storage of its own here, empty, in S3_ENDPOINT, S3_BUCKET, " +
                             $"S3_ACCESS_KEY_ID and S3_SECRET_ACCESS_KEY. Change its code from {store.Name}'s API to an S3 client, and copy over the files it still needs.");
            return;
        }
        var url = await _steps.ConnectionStringAsync(app.AppId, databaseId, ct);
        var given = new List<string>();
        foreach (var group in users.Where(u => run.Made.ContainsKey(u.Service.Key)).GroupBy(u => u.Service.Key))
        {
            var target = run.Made[group.Key];
            var service = group.First().Service;
            var values = new List<GitAppVariable>();
            foreach (var use in group.DistinctBy(u => (u.Variable, u.Part)))
            {
                if (use.Service.Key == owner.Key && use.Variable == variable) continue;
                // Upstash's REST API's address and tokens: Gitberth sets them from the Redis at every deploy (the KV stand-in).
                if (SetFromRedis(store, use.Variable)) continue;
                foreach (var (scope, old, buildTime) in Instances(p, service, use.Variable, store))
                    if (url is not null && MovedValue(url, old, use.Part, store.Kind) is { } value)
                        values.Add(new GitAppVariable(use.Variable, value, Secret: use.Part is DatastorePart.Url or DatastorePart.Password, BuildTime: buildTime, Scope: scope));
            }
            values.AddRange(NoTlsSettings(p, service, store));
            values = values.DistinctBy(v => (v.Key, v.Scope)).ToList();
            if (values.Count == 0) continue;
            try
            {
                await _steps.SetVariablesAsync(target.AppId, values, ct);
                given.Add($"{Join(values.Select(v => v.Key).Distinct().ToList())} of {target.Name}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                job.Left(p.Name, $"{p.Name}: set {Join(values.Select(v => v.Key).Distinct().ToList())} of {target.Name} from {app.Name}'s database (its Settings › Databases copies its connection string): {Said(ex).TrimEnd('.')}.");
            }
        }
        var detail = $"{done.Message.Split(". ")[0].TrimEnd('.')}, in {variable} of {app.Name}." + (given.Count > 0 ? $" Its address went into {Join(given)} too." : "");
        job.Set(madeStep, MoveStepState.Done, detail, app.Key);
        await CopyAsync(job, run, store, copyStep, app, databaseId);
        // Then each app whose code talks to it with its old host's own driver: what that driver's stand-in sets, when there's one.
        if (url is not null && store.Kind == DatastoreKind.Postgres) await StandInsAsync(job, run, users, store, databaseId, url, madeStep);
    }

    // The data, from the old database's address into the new one, empty. One Gitberth can't reach starts empty, whichever was
    // chosen: its data comes over later, from a dump of it.
    private async Task CopyAsync(MoveJob job, ProjectRun run, MoveDatastore store, MoveStep? copyStep, MadeApp app, int databaseId)
    {
        var p = run.Project;
        var later = $"Copy its data later with Import data › Upload a dump on {app.Name}'s Databases.";
        if (copyStep is null)
        {
            if (store is { Kind: DatastoreKind.Postgres or DatastoreKind.MySql or DatastoreKind.Mongo, Unreachable: { Length: > 0 } outOfReach })
                job.Left(p.Name, $"{p.Name}: {store.Name} starts empty ({outOfReach.TrimEnd('.')}). {later}");
            return;
        }
        if (store.Url is not { Length: > 0 } source)
        {
            var why = store.Unreachable ?? $"{MovedFrom.HostName(p.Host)} gave no address that reaches it from here.";
            job.Set(copyStep, MoveStepState.Skipped, $"Not copied: {why.TrimEnd('.')}.", app.Key);
            job.Left(p.Name, $"{p.Name}: {store.Name} starts empty ({why.TrimEnd('.')}). {later}");
            return;
        }
        job.Set(copyStep, MoveStepState.Running);
        var imported = await Guard(() => _steps.ImportAsync(app.AppId, databaseId, source, CancellationToken.None), r => new ImportResult(false, r, []));
        if (imported.Ok)
        {
            job.Set(copyStep, MoveStepState.Done, imported.Warnings.Count == 0 ? imported.Message
                : $"{imported.Message} Some objects were left out: {string.Join(" ", imported.Warnings.Take(3).Select(w => Masking.Text(w)))}", app.Key);
            return;
        }
        run.Held[store.Key] = $"Not deployed: the data of {store.Name} didn't all copy. Import it again with Replace, then deploy.";
        job.Set(copyStep, MoveStepState.Failed, imported.Message, app.Key);
        job.Left(p.Name, $"{p.Name}: the data of {store.Name} didn't all copy ({imported.Message.TrimEnd('.')}). On {app.Name}'s Settings › Databases, use Import data with Replace, then deploy the apps that use it.");
    }

    // The move's one new MongoDB server, as this project's step says it: set up when the first MongoDB database that goes on
    // it needs it, and waited for by every other; its container, or why it didn't come to be.
    private async Task<ServerMade> NewMongoServerAsync(MoveJob job, ProjectRun run)
    {
        var p = run.Project;
        var step = run.NewMongoServer;
        if (step is { State: MoveStepState.Waiting })
            job.Set(step, MoveStepState.Running, $"Setting it up as Settings › Databases does: {MongoServers.ImageText} pulled, then started, until it takes connections.");
        var made = run.MongoSetUp is { } setUp
            ? await Guard(() => setUp.Value, why => new ServerMade(null, why))
            : new ServerMade(null, "The move had no MongoDB server to set up.");
        if (step is { State: MoveStepState.Running })
        {
            if (made.Container is { } container) job.Set(step, MoveStepState.Done, $"{container} is set up, and takes connections.", container);
            else
            {
                var why = (made.Problem ?? "it didn't come to be").TrimEnd('.');
                job.Set(step, MoveStepState.Failed, $"Gitberth couldn't set up a MongoDB server: {why}.");
                job.Left(p.Name, $"{p.Name}: Gitberth couldn't set up a MongoDB server ({why}). Create one in Settings › Databases, then give each app its database on its Settings › Databases.");
            }
        }
        return made;
    }

    // The move's one new MySQL server, as this project's step says it: set up when the first MySQL database that goes on it
    // needs it, and waited for by every other; its container, or why it didn't come to be.
    private async Task<ServerMade> NewMySqlServerAsync(MoveJob job, ProjectRun run)
    {
        var p = run.Project;
        var step = run.NewMySqlServer;
        if (step is { State: MoveStepState.Waiting })
            job.Set(step, MoveStepState.Running, $"Setting it up as Settings › Databases does: {MySqlServers.ImageText(DatabaseKind.MySql)} pulled, then started, until it takes connections.");
        var made = run.MySqlSetUp is { } setUp
            ? await Guard(() => setUp.Value, why => new ServerMade(null, why))
            : new ServerMade(null, "The move had no MySQL server to set up.");
        if (step is { State: MoveStepState.Running })
        {
            if (made.Container is { } container) job.Set(step, MoveStepState.Done, $"{container} is set up, and takes connections.", container);
            else
            {
                var why = (made.Problem ?? "it didn't come to be").TrimEnd('.');
                job.Set(step, MoveStepState.Failed, $"Gitberth couldn't set up a MySQL server: {why}.");
                job.Left(p.Name, $"{p.Name}: Gitberth couldn't set up a MySQL server ({why}). Create one in Settings › Databases, then give each app its database on its Settings › Databases.");
            }
        }
        return made;
    }

    // The move's one new Postgres server, as this project's step says it: set up when the first database that goes on it
    // needs it, and waited for by every other; its container, or why it didn't come to be.
    private async Task<ServerMade> NewServerAsync(MoveJob job, ProjectRun run)
    {
        var p = run.Project;
        var step = run.NewServer;
        if (step is { State: MoveStepState.Waiting })
            job.Set(step, MoveStepState.Running, "Setting it up as Settings › Databases does: its image pulled, then started, until it takes connections.");
        var made = run.ServerSetUp is { } setUp
            ? await Guard(() => setUp.Value, why => new ServerMade(null, why))
            : new ServerMade(null, "The move had no server to set up.");
        if (step is { State: MoveStepState.Running })
        {
            if (made.Container is { } container) job.Set(step, MoveStepState.Done, $"{container} is set up, and takes connections.", container);
            else
            {
                var why = (made.Problem ?? "it didn't come to be").TrimEnd('.');
                job.Set(step, MoveStepState.Failed, $"Gitberth couldn't set up a Postgres server: {why}.");
                job.Left(p.Name, $"{p.Name}: Gitberth couldn't set up a Postgres server ({why}). Create one in Settings › Databases, then give each app its database on its Settings › Databases.");
            }
        }
        return made;
    }

    // After a database is made here (and its data copied), each app of it whose code talks to it with a driver that only
    // reaches its old host (as the review read it): the variables that driver's stand-in answers with, set on the app over
    // the ones the move set. It's asked with each scope's old value of the app's variables that held the database's
    // address (which of the stand-in's names each gets). One that couldn't stand in is left for the owner, with why.
    private async Task StandInsAsync(MoveJob job, ProjectRun run, List<(MoveService Service, string Variable, DatastorePart Part)> users, MoveDatastore store,
        int databaseId, string url, MoveStep madeStep)
    {
        var p = run.Project;
        foreach (var service in users.Select(u => u.Service).Distinct().Where(s => s.Driver is not null && run.Made.ContainsKey(s.Key)))
        {
            var made = run.Made[service.Key];
            var driver = service.Driver!;
            var uses = users.Where(u => u.Service == service).ToList();
            var olds = uses.DistinctBy(u => (u.Variable, u.Part))
                .SelectMany(u => Instances(p, service, u.Variable, store).Select(i => new StandInValue(u.Variable, u.Part, i.Scope, i.Old, i.BuildTime)))
                .ToList();
            var ask = new StandInAsk(made.AppId, KeyOf(made), made.Name, databaseId, driver, url, uses.Select(u => u.Variable).Distinct().ToList(), olds);
            string? failed = null;
            var set = await Guard<IReadOnlyList<GitAppVariable>>(() => _steps.StandInAsync(ask, CancellationToken.None), why =>
            {
                failed = why;
                return [];
            });
            if (failed is not null)
            {
                job.Left(p.Name, $"{p.Name}: Gitberth's stand-in for {driver.Host} couldn't be set up for {made.Name} ({failed.TrimEnd('.')}), so it can't reach {store.Name} " +
                                 $"here with {driver.Name}. Switch it to the pg driver, or point its variables back at {driver.Host} on its Environment tab.");
                continue;
            }
            if (set.Count == 0) continue;
            var names = Join(set.Select(v => v.Key).Distinct().ToList());
            try
            {
                await _steps.SetVariablesAsync(made.AppId, set, CancellationToken.None);
                job.Set(madeStep, MoveStepState.Done, $"{madeStep.Detail} {made.Name} reaches it with {driver.Name} through Gitberth's stand-in for {driver.Host} ({names} set)." +
                    (service.OwnDockerfile ? " " + ComesUp.OwnDockerfileLine(made.Name) : ""), madeStep.AppKey);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                job.Left(p.Name, $"{p.Name}: {made.Name}'s {driver.Name} doesn't reach {store.Name} here yet: set {names} on its Environment tab ({Said(ex).TrimEnd('.')}).");
            }
        }
    }

    private async Task PrivateNamesAsync(MoveJob job, ProjectRun run, List<MoveService> apps, MoveStep step)
    {
        job.Set(step, MoveStepState.Running);
        var lines = new List<string>();
        foreach (var holder in apps.Where(s => run.Made.ContainsKey(s.Key)))
        {
            var changed = new List<GitAppVariable>();
            foreach (var v in holder.Variables.Where(v => Usable(v) && v.PointsAt is not null))
            {
                if (apps.FirstOrDefault(s => s.Key == v.PointsAt) is not { PrivateHosts.Count: > 0 } target || !run.Made.TryGetValue(target.Key, out var made)) continue;
                var value = v.Value!;
                foreach (var host in target.PrivateHosts.Where(h => h.Length > 0).OrderByDescending(h => h.Length)) value = RenameHost(value, host, made.Slug);
                if (value == v.Value) continue;
                changed.Add(Own(v) with { Value = value });
                lines.Add($"{v.Key} of {run.Made[holder.Key].Name} reaches {made.Name} as {made.Slug}");
            }
            if (changed.Count == 0) continue;
            try
            {
                await _steps.SetVariablesAsync(run.Made[holder.Key].AppId, changed, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                job.Set(step, MoveStepState.Failed, Said(ex));
                job.Left(run.Project.Name, $"{run.Project.Name}: {Join(changed.Select(c => c.Key).ToList())} of {run.Made[holder.Key].Name} still name the other apps by {MovedFrom.HostName(run.Project.Host)}'s private names: change them on its Environment tab.");
                return;
            }
        }
        job.Set(step, lines.Count == 0 ? MoveStepState.Skipped : MoveStepState.Done,
            lines.Count == 0 ? "No variable named another service by its private name." : string.Join("; ", lines) + ".");
    }

    private async Task DomainsAsync(MoveJob job, ProjectRun run, List<MoveService> apps)
    {
        var p = run.Project;
        var blocked = await Guard(() => _steps.DomainsBlockedAsync(CancellationToken.None), r => r);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Every domain first, then the ones that redirect to another (a redirect twin needs its domain added).
        foreach (var (s, d, step) in run.Domains.OrderBy(x => x.Domain.RedirectTo is null ? 0 : 1))
        {
            if (!run.Made.TryGetValue(s.Key, out var made))
            {
                job.Set(step, MoveStepState.Skipped, NotMade(apps, s.Key));
                continue;
            }
            if (blocked is not null)
            {
                job.Set(step, MoveStepState.Skipped, blocked, made.Key);
                job.Left(p.Name, $"{p.Name}: {blocked.TrimEnd('.')}. Then add {d.Hostname} in {made.Name}'s Domains card, on its Network tab.");
                continue;
            }
            job.Set(step, MoveStepState.Running);
            if (d.RedirectTo is { } to)
            {
                // www.example.com → example.com: example.com's redirect twin, once it's this app's.
                if (string.Equals(DomainService.TwinOf(d.Hostname), to, StringComparison.OrdinalIgnoreCase) && added.Contains(to))
                {
                    var error = await Guard(() => _steps.RedirectAsync(made.AppId, to, CancellationToken.None), r => r);
                    if (error is null) job.Set(step, MoveStepState.Done, $"{d.Hostname} redirects to {to}, as it did on {MovedFrom.HostName(p.Host)}.", made.Key);
                    else
                    {
                        job.Set(step, MoveStepState.Failed, error, made.Key);
                        job.Left(p.Name, $"{p.Name}: turn on {d.Hostname}'s redirect in {made.Name}'s Domains card, on its Network tab ({error.TrimEnd('.')}).");
                    }
                }
                else
                {
                    job.Set(step, MoveStepState.Skipped, $"It redirected to {to} on {MovedFrom.HostName(p.Host)}, which isn't one of {made.Name}'s domains here.", made.Key);
                    job.Left(p.Name, $"{p.Name}: {d.Hostname} redirected to {to}: set that redirect up where its DNS is.");
                }
                continue;
            }
            var refused = await Guard(() => _steps.AddDomainAsync(made.AppId, d.Hostname, CancellationToken.None), r => r);
            if (refused is null)
            {
                added.Add(d.Hostname);
                job.Set(step, MoveStepState.Done, "Added. Its DNS stays where it is until you press Point it here.", made.Key);
            }
            else
            {
                job.Set(step, MoveStepState.Failed, refused, made.Key);
                job.Left(p.Name, $"{p.Name}: add {d.Hostname} in {made.Name}'s Domains card, on its Network tab ({refused.TrimEnd('.')}).");
            }
        }
        // The main domain, when it isn't the first one added.
        foreach (var s in apps.Where(s => run.Made.ContainsKey(s.Key)))
        {
            var mine = s.Domains.Where(d => d.Include && d.RedirectTo is null && added.Contains(d.Hostname)).ToList();
            if (mine.Count > 1 && mine.FirstOrDefault(d => d.Main) is { } main && main != mine[0])
                await Guard(() => _steps.SetMainDomainAsync(run.Made[s.Key].AppId, main.Hostname, CancellationToken.None), r => r);
        }
    }

    // One line in the audit log per project: names and counts only; for one that wasn't moved in, why (what its steps said,
    // which never holds a secret).
    private void Audited(MoveJob job, ProjectRun run, string? unmoved)
    {
        if (_audit is null) return;
        var p = run.Project;
        var apps = run.Made.Count;
        var databases = run.Databases.Count(d => d.Made.State == MoveStepState.Done);
        var domains = run.Domains.Count(d => d.Step.State == MoveStepState.Done && d.Domain.RedirectTo is null);
        var failed = run.All.Count(s => s.State == MoveStepState.Failed);
        var summary = unmoved is not null
            ? $"Didn't move in {p.Name} from {MovedFrom.HostName(p.Host)}: {unmoved}{(unmoved.EndsWith('.') ? "" : ".")}"
            : $"Moved in {p.Name} from {MovedFrom.HostName(p.Host)}: {Count(apps, "app")}, {Count(databases, "database")}, {Count(domains, "domain")}"
              + (failed > 0 ? $"; {Count(failed, "step")} didn't go through." : ".");
        var first = run.Made.Values.FirstOrDefault();
        _audit.Record(new Audit.AuditEntry("app.moved-in", summary)
        {
            Outcome = unmoved is not null || apps == 0 && run.Apps.Count > 0 ? Audit.AuditOutcome.Failed : Audit.AuditOutcome.Succeeded,
            AppId = first?.AppId, AppName = first?.Name, Container = first?.Key, Target = p.Name,
            Changes =
            [
                new("From", null, $"{MovedFrom.HostName(p.Host)} {MovedFrom.UnitName(p.Host)} {p.Name}"),
                .. run.Made.Count > 0 ? new[] { new Audit.AuditChange("Apps", null, Join(run.Made.Values.Select(m => m.Name).ToList())) } : [],
            ],
        });
    }

    // ---- Helpers ----

    // A variable that comes over: kept on the review, with a value (an unreadable one's typed in).
    internal static bool Usable(MoveVariable v) => v.Include && v.Value is not null && !(v.Unreadable && v.Value.Length == 0);

    private static GitAppVariable Own(MoveVariable v) => new(v.Key, v.Value ?? "", v.Secret, v.BuildTime, v.Scope);

    // A variable the move sets once its app is made (a database's address, or a part of it): at build time as the app's own
    // of that name came over, else as its host's variables are.
    private static bool BuildTimeOf(MoveProject p, MoveService s, string key) =>
        s.Variables.FirstOrDefault(v => v.Key == key)?.BuildTime ?? MoveVariables.AtBuild(p.Host, new MoveVariable { Key = key });

    // Whether a shared variable reaches the service.
    private static bool Uses(MoveVariable shared, MoveService s) => shared.UsedBy.Count == 0 || shared.UsedBy.Contains(s.Key);

    // A shared variable that goes to Settings › Shared variables: one that comes over, unless it holds the address of a
    // database that moves here (each app that used it gets the new one as its own instead).
    internal static bool Shares(MoveProject p, MoveVariable v) => Usable(v) && !BoundToMovedStore(p, null, v);

    // A database Gitberth makes here: a Postgres or a Redis copied or started empty, or file storage started empty.
    private static bool Makes(MoveDatastore store) => store.Kind is DatastoreKind.Postgres or DatastoreKind.Redis or DatastoreKind.Storage or DatastoreKind.MySql or DatastoreKind.Mongo
                                                      && ChoiceOf(store) is DataChoice.Copy or DataChoice.Empty;

    // A variable whose value comes from a database made here: it's set once the database is (s: the app it's of; null for a
    // shared one).
    internal static bool BoundToMovedStore(MoveProject p, MoveService? s, MoveVariable v) => p.Datastores.Any(d => Makes(d) && PointsAtStore(p, s, v, d));

    /// <summary>
    /// Whether a variable (one scope of it) holds a datastore's address or a part of it: it names it, or its app uses that name
    /// for it (s: the app it's of; null for a shared one). A value for previews alone of such a name is the datastore's only
    /// when it's production's value or names its host: another database for previews (a Neon branch of their own) stays as it
    /// was.
    /// </summary>
    internal static bool PointsAtStore(MoveProject p, MoveService? s, MoveVariable v, MoveDatastore d)
    {
        if (v.PointsAt == d.Key) return true;
        if (s is null || !d.UsedBy.Any(u => u.ServiceKey == s.Key && u.Variable == v.Key)) return false;
        if (v.Scope != EnvScope.Preview || v.Value is not { Length: > 0 } value) return true;
        var production = s.Variables.Where(o => o.Key == v.Key && o.Scope != EnvScope.Preview).Select(o => o.Value).OfType<string>().ToList();
        if (production.Count == 0 || production.Contains(value, StringComparer.Ordinal)) return true;
        return MoveVariables.HostIn(value) is { } host && HostsOf(p, d).Contains(Direct(host));
    }

    // The hosts a datastore is reached at, as its address and production's values of its apps' variables name them (a Neon
    // pooler's as its endpoint's).
    private static HashSet<string> HostsOf(MoveProject p, MoveDatastore d)
    {
        var values = new List<string?> { d.Url };
        foreach (var s in p.Services)
            values.AddRange(s.Variables.Where(v => v.Scope is EnvScope.All or EnvScope.Production && (v.PointsAt == d.Key || d.UsedBy.Any(u => u.ServiceKey == s.Key && u.Variable == v.Key)))
                .Select(v => v.Value));
        return values.Select(MoveVariables.HostIn).OfType<string>().Select(Direct).ToHashSet(StringComparer.Ordinal);
    }

    // A Neon pooler's host as its endpoint's (ep-cool-123456-pooler.… → ep-cool-123456.…); any other as it is.
    private static string Direct(string host)
    {
        var dot = host.IndexOf('.');
        return dot > 0 && host[..dot].EndsWith("-pooler", StringComparison.Ordinal) ? host[..(dot - "-pooler".Length)] + host[dot..] : host;
    }

    // Who used a datastore: its uses, any variable that points at it without being listed, as its whole address, and the apps
    // that take a shared variable that does.
    internal static List<(MoveService Service, string Variable, DatastorePart Part)> Users(MoveProject p, IReadOnlyList<MoveService> apps, MoveDatastore store)
    {
        var list = new List<(MoveService Service, string Variable, DatastorePart Part)>();
        foreach (var use in store.UsedBy)
            if (apps.FirstOrDefault(s => s.Key == use.ServiceKey) is { } s) list.Add((s, use.Variable, use.Part));
        foreach (var s in apps)
            foreach (var v in s.Variables.Where(v => v.Include && v.PointsAt == store.Key && !store.UsedBy.Any(u => u.ServiceKey == s.Key && u.Variable == v.Key)))
                list.Add((s, v.Key, DatastorePart.Url));
        foreach (var v in p.Shared.Where(v => v.Include && v.PointsAt == store.Key))
            foreach (var s in apps.Where(s => Uses(v, s) && !list.Any(u => u.Service == s && u.Variable == v.Key)))
                list.Add((s, v.Key, DatastorePart.Url));
        return list;
    }

    /// <summary>
    /// The app a database made here goes to, and the variable Gitberth sets from it at every deploy, as the move picks them:
    /// the first of <paramref name="apps"/> that uses it, and that app's first whole URL of it (DATABASE_URL stays
    /// DATABASE_URL), else its kind's own (DATABASE_URL, REDIS_URL). Null when none of them uses it.
    /// </summary>
    internal static (MoveService Owner, string Variable)? GitberthVariable(MoveProject p, IReadOnlyList<MoveService> apps, MoveDatastore d)
    {
        var users = Users(p, apps, d);
        if (users.Count == 0) return null;
        var owner = users[0].Service;
        var kind = DatabaseKindOf(d.Kind);
        if (kind == DatabaseKind.Storage) return (owner, StorageServer.Variable);
        return (owner, users.FirstOrDefault(u => u.Service == owner && u.Part == DatastorePart.Url && !SetFromRedis(d, u.Variable)).Variable ?? DatabaseService.DefaultVariable(kind));
    }

    /// <summary>
    /// Whether a variable of a Redis made here is one Gitberth sets from it at every deploy besides its own: Upstash's REST API's
    /// address and tokens (KV_REST_API_URL, KV_REST_API_TOKEN…), which the KV stand-in answers. They're never its variable.
    /// </summary>
    internal static bool SetFromRedis(MoveDatastore d, string variable) => d.Kind == DatastoreKind.Redis && KvStandIn.RestNames.Contains(variable);

    // Each scope an app's variable held a datastore's address (or a part of it) in, with its value then and whether its build
    // gets it: each of its own of that name that's ticked and points at it; else one for every deploy (a use the host listed
    // with no variable of the app's own: a shared one's, with its value; an add-on's).
    private static List<(EnvScope Scope, string? Old, bool BuildTime)> Instances(MoveProject p, MoveService s, string key, MoveDatastore store)
    {
        var own = s.Variables.Where(v => v.Key == key).ToList();
        if (own.Count > 0) return own.Where(v => v.Include && PointsAtStore(p, s, v, store)).Select(v => (v.Scope, v.Value, v.BuildTime)).ToList();
        var shared = p.Shared.FirstOrDefault(v => v.Key == key && v.PointsAt == store.Key && Uses(v, s));
        return [(shared?.Scope ?? EnvScope.All, shared?.Value, shared?.BuildTime ?? BuildTimeOf(p, s, key))];
    }

    // The value an app's variable held a datastore's address in, production's first: what Gitberth's own is made from.
    private static string? OldValue(MoveProject p, MoveService s, string key, MoveDatastore store) =>
        Instances(p, s, key, store).OrderBy(i => i.Scope == EnvScope.Preview ? 1 : 0).Select(i => i.Old).FirstOrDefault(o => o is { Length: > 0 });

    /// <summary>
    /// The new database's value for a variable that held the old one's address or a part of it (<paramref name="old"/>: its
    /// value then, when it could be read): a whole Postgres URL with its query fixed for a server here (<see cref="MovedUrls"/>),
    /// a Redis's as redis://, or the part (host, port, user, password, database) it held.
    /// </summary>
    internal static string? MovedValue(string url, string? old, DatastorePart part, DatastoreKind kind) => part switch
    {
        DatastorePart.Url when kind == DatastoreKind.Postgres => MovedUrls.Postgres(url, old),
        DatastorePart.Url when kind == DatastoreKind.Redis => MovedUrls.Redis(url),
        DatastorePart.Url when kind == DatastoreKind.MySql => MovedUrls.MySql(url, old),
        DatastorePart.Url when kind == DatastoreKind.Mongo => MovedUrls.Mongo(url, old),
        DatastorePart.Url => url,
        _ => PartOf(MovedUrls.WithoutQuery(url), part, kind),
    };

    // libpq's own settings that would still ask a Postgres here for TLS where a URL doesn't say (PGSSLMODE=require, or
    // node-postgres's no-verify; PGCHANNELBINDING=require): disable, in each scope, on an app whose every Postgres moves here.
    // One that stays where it is may need TLS over the internet, so they stay as they were for an app that uses one.
    private static IEnumerable<GitAppVariable> NoTlsSettings(MoveProject p, MoveService s, MoveDatastore store)
    {
        if (store.Kind != DatastoreKind.Postgres || StoresOf(p, s).Any(d => d.Kind == DatastoreKind.Postgres && !Makes(d))) yield break;
        foreach (var v in s.Variables.Where(v => v.Include && v.Value is { } value && v.Key switch
                 {
                     "PGSSLMODE" => value.Trim().ToLowerInvariant() is "require" or "verify-ca" or "verify-full" or "no-verify",
                     "PGCHANNELBINDING" => value.Trim().Equals("require", StringComparison.OrdinalIgnoreCase),
                     _ => false,
                 }))
            yield return new GitAppVariable(v.Key, "disable", Secret: false, BuildTime: v.BuildTime, Scope: v.Scope);
    }

    // The datastores a service used.
    private static IEnumerable<MoveDatastore> StoresOf(MoveProject p, MoveService s) =>
        p.Datastores.Where(d => d.UsedBy.Any(u => u.ServiceKey == s.Key) || s.Variables.Any(v => v.Include && v.PointsAt == d.Key));

    /// <summary>One part of a connection string: the whole of it, or its host, port, user, password or database.</summary>
    internal static string? PartOf(string url, DatastorePart part, DatastoreKind kind)
    {
        if (part == DatastorePart.Url) return url;
        if (kind == DatastoreKind.Mongo && DatabaseUrls.ParseMongo(url) is { } mongo)
            return part switch
            {
                DatastorePart.Host => mongo.Host,
                DatastorePart.Port => (mongo.Hosts[0].Port ?? MongoScripts.Port).ToString(CultureInfo.InvariantCulture),
                DatastorePart.User => mongo.User,
                DatastorePart.Password => mongo.Password,
                DatastorePart.Database => mongo.Database,
                _ => null,
            };
        if (kind == DatastoreKind.MySql && DatabaseUrls.ParseMySql(url) is { } my)
            return part switch
            {
                DatastorePart.Host => my.Host,
                DatastorePart.Port => (my.Port ?? MySqlSql.Port).ToString(CultureInfo.InvariantCulture),
                DatastorePart.User => my.User,
                DatastorePart.Password => my.Password,
                DatastorePart.Database => my.Database,
                _ => null,
            };
        if (kind == DatastoreKind.Postgres && DatabaseUrls.ParsePostgres(url) is { } pg)
            return part switch
            {
                DatastorePart.Host => pg.Host,
                DatastorePart.Port => (pg.Port ?? 5432).ToString(CultureInfo.InvariantCulture),
                DatastorePart.User => pg.User,
                DatastorePart.Password => pg.Password,
                DatastorePart.Database => pg.Database,
                _ => null,
            };
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var info = uri.UserInfo.Split(':', 2);
        return part switch
        {
            DatastorePart.Host => uri.Host,
            DatastorePart.Port => (uri.IsDefaultPort ? 6379 : uri.Port).ToString(CultureInfo.InvariantCulture),
            DatastorePart.User => info[0].Length > 0 ? Uri.UnescapeDataString(info[0]) : "default",
            DatastorePart.Password => info.Length > 1 ? Uri.UnescapeDataString(info[1]) : null,
            DatastorePart.Database => uri.AbsolutePath.Trim('/') is { Length: > 0 } db ? db : "0",
            _ => null,
        };
    }

    /// <summary>
    /// The value with a host's name in it (a whole name: api.railway.internal in http://api.railway.internal:8080, never
    /// inside a longer one) changed to another, case aside.
    /// </summary>
    internal static string RenameHost(string value, string host, string to)
    {
        var text = new StringBuilder();
        var from = 0;
        while (from <= value.Length)
        {
            var at = value.IndexOf(host, from, StringComparison.OrdinalIgnoreCase);
            if (at < 0) break;
            var end = at + host.Length;
            var whole = (at == 0 || !(char.IsAsciiLetterOrDigit(value[at - 1]) || value[at - 1] is '-' or '.'))
                && (end == value.Length || !(char.IsAsciiLetterOrDigit(value[end]) || value[end] == '-'
                    || value[end] == '.' && end + 1 < value.Length && char.IsAsciiLetterOrDigit(value[end + 1])));
            text.Append(value, from, at - from).Append(whole ? to : value.Substring(at, host.Length));
            from = end;
        }
        return text.Append(value, from, value.Length - from).ToString();
    }

    // Two services build the same code: one repo (however it's written), branch and folder; or run one image.
    private static bool SameCode(MoveCode a, MoveCode b) =>
        RepoKey(a.RepoUrl) is { } repo ? repo == RepoKey(b.RepoUrl)
            && string.Equals(Blank(a.Branch), Blank(b.Branch), StringComparison.Ordinal)
            && string.Equals(Blank(a.Folder?.Trim('/')), Blank(b.Folder?.Trim('/')), StringComparison.Ordinal)
        : RepoKey(b.RepoUrl) is null && Blank(a.Image) is { } image && string.Equals(image, Blank(b.Image), StringComparison.OrdinalIgnoreCase);

    /// <summary>An app the move made: from a repo, or from an image (only created: started last).</summary>
    private sealed record MadeApp(int AppId, string Name, string? Key, string Slug, bool FromImage);

    // The image a service runs when it has no repo: it's made as New app › Registry image makes an app.
    private static string? ImageOf(MoveService s) => string.IsNullOrWhiteSpace(s.Code.RepoUrl) && Blank(s.Code.Image) is { } image ? image : null;

    // An image's app has no previews: its variables are production's (a production value over one for every deploy).
    private static ServiceImage ServiceImageOf(MoveService s, string image, IReadOnlyList<GitAppVariable> variables) => new(s.Name, image)
    {
        Env = variables.Where(v => v.Scope is EnvScope.All or EnvScope.Production).GroupBy(v => v.Key, StringComparer.Ordinal)
            .Select(g => g.OrderBy(v => v.Scope == EnvScope.Production ? 0 : 1).First())
            .Select(v => new EnvSetting(v.Key, v.Value, Secret: v.Secret ?? Masking.IsSecret(v.Key, v.Value))).ToList(),
        Port = s.Role == ServiceRole.Worker ? null : s.Port,
        Private = s.Role == ServiceRole.Private,
        Worker = s.Role == ServiceRole.Worker,
        HealthPath = s.Role == ServiceRole.Worker ? null : s.HealthPath,
        MemoryMb = s.MemoryMb,
        Cpus = s.Cpus,
        Volumes = VolumesOf(s.Volumes),
    };

    /// <summary>A repo however it's written (with .git, a / at the end, in capitals), as one key; null for none.</summary>
    internal static string? RepoKey(string? url)
    {
        var text = url?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(text)) return null;
        if (text.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) text = text[..^4];
        return text.ToLowerInvariant();
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // A volume's short name: its own when it's one Docker takes, else its folder's last part.
    private static List<GitAppVolume> VolumesOf(IReadOnlyList<MoveVolume> volumes)
    {
        var list = new List<GitAppVolume>();
        foreach (var v in volumes.Where(v => v.MountPath.StartsWith('/')))
        {
            var basis = v.Name is { Length: > 0 } own ? own : v.MountPath.TrimEnd('/').Split('/')[^1];
            var name = new string(basis.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).Trim('-', '.', '_');
            if (name.Length == 0) name = "data";
            var unique = name;
            for (var n = 2; list.Any(o => o.Name == unique); n++) unique = $"{name}-{n.ToString(CultureInfo.InvariantCulture)}";
            list.Add(new GitAppVolume(unique, v.MountPath.TrimEnd('/') is { Length: > 0 } target ? target : "/"));
        }
        return list;
    }

    private static string NotMade(List<MoveService> apps, string key) =>
        $"Not done: {apps.FirstOrDefault(s => s.Key == key)?.Name ?? "its app"} wasn't made.";

    // An exception's words as a step says them: never a password a URL in them might hold.
    private static string Said(Exception ex) => ex is GitAppException or HostRefusedException ? ex.Message : Masking.Text(ex.Message);

    // A step's own call, whose unexpected failure becomes its answer rather than the move's.
    private async Task<T> Guard<T>(Func<Task<T>> call, Func<string, T> failed)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("A move-in step failed: {Why}", Masking.Text(ex.Message));
            return failed(Said(ex));
        }
    }

    internal static string RoleWord(ServiceRole role) => role switch
    {
        ServiceRole.Static => "a site",
        ServiceRole.Private => "a private web app",
        ServiceRole.Worker => "a worker",
        ServiceRole.Cron => "a scheduled job",
        _ => "a web app",
    };

    /// <summary>The kind of Gitberth database a datastore made here is: a Redis, file storage, else a Postgres.</summary>
    internal static DatabaseKind DatabaseKindOf(DatastoreKind kind) => kind switch
    {
        DatastoreKind.Redis => DatabaseKind.Redis, DatastoreKind.Storage => DatabaseKind.Storage, DatastoreKind.MySql => DatabaseKind.MySql,
        DatastoreKind.Mongo => DatabaseKind.MongoDb, _ => DatabaseKind.Postgres,
    };

    internal static string KindWord(DatastoreKind kind) => kind switch
    {
        DatastoreKind.Postgres => "Postgres",
        DatastoreKind.Redis => "Redis",
        DatastoreKind.MySql => "MySQL",
        DatastoreKind.Mongo => "MongoDB",
        DatastoreKind.Storage => "file storage",
        _ => "other",
    };

    private static string SharedNames(List<MoveVariable> shared) =>
        shared.Count <= 3 ? Join(shared.Select(v => v.Key).ToList()) : $"{shared.Count.ToString(CultureInfo.InvariantCulture)} variables";

    internal static string Count(int n, string word) => $"{n.ToString(CultureInfo.InvariantCulture)} {word}{(n == 1 ? "" : "s")}";

    internal static string Join(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };

    /// <summary>
    /// Sets variables on a Git app's own (its Environment tab's), each in its scope, over the one of the same name and scope:
    /// a value moved in wins over what the app had of it there, and every other variable the app had stays as it was (a
    /// value for another scope of the name too: a deploy then takes its own scope's over one for every deploy).
    /// </summary>
    internal static void SetOwn(AppDefinition app, IReadOnlyList<GitAppVariable> variables, SecretProtector protector)
    {
        foreach (var v in variables)
        {
            var row = app.EnvVars.FirstOrDefault(e => e.Key == v.Key && e.Scope == v.Scope);
            if (row is null) app.EnvVars.Add(row = new EnvVar { Key = v.Key, Scope = v.Scope });
            row.ProtectedValue = protector.Protect(v.Value);
            row.IsSecret = v.Secret ?? Masking.IsSecret(v.Key, v.Value);
            row.BuildTime = v.BuildTime || Detection.EnvRules.IsRailpackKey(v.Key);
        }
        app.UpdatedAt = DateTime.UtcNow;
    }

    // ---- The live steps, over Gitberth's own services ----

    private sealed class LiveSteps(GitAppFactory factory, SharedVariableService shared, ReleaseCommands releases, CommandJobs jobs, DatabaseService databases,
        DomainService domains, AppActions actions, IDbContextFactory<GitberthDb> dbFactory, SecretProtector protector, MoveImages images,
        Lazy<AppSettingsService> settings, GitTokens tokens, GitClient git, GitberthOptions options, AppService apps, AddressBook book,
        IHttpClientFactory http, DatabaseServers servers, RepoVariables repoVariables, IHostDriverStandIn standIn, Sites.SiteService? sites, MySqlServers? mysql = null,
        MongoServers? mongo = null, Previews.PreviewService? previews = null) : IMoveSteps
    {
        public async Task<IReadOnlyList<string>> AddEnvironmentsAsync(int appId, IReadOnlyList<MoveEnvironment> environments, IReadOnlyList<MoveVariable> variables,
            CancellationToken ct)
        {
            var left = new List<string>();
            if (previews is null) return [.. environments.Select(e => $"the environment {e.Name} wasn't added: add it on the app's Environments tab")];
            foreach (var e in environments)
            {
                var added = await previews.AddEnvironmentAsync(appId, new Previews.EnvironmentRequest(e.Name, e.Branch), ct);
                if (added.Problem is { } problem) left.Add($"the environment {e.Name} (following {e.Branch}) wasn't added: {problem.TrimEnd('.')}");
            }
            if (variables.Count == 0) return left;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var app = await db.Apps.Include(a => a.EnvVars).FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (app is null) return left;
            foreach (var v in variables.Where(v => v.Value is not null && v.Environment.Length > 0))
            {
                var row = app.EnvVars.FirstOrDefault(r => r.Key == v.Key && r.Scope == EnvScope.Environment && r.Environment == v.Environment);
                if (row is null) app.EnvVars.Add(row = new EnvVar { Key = v.Key, Scope = EnvScope.Environment, Environment = v.Environment });
                row.ProtectedValue = protector.Protect(v.Value!);
                row.IsSecret = v.Secret || Masking.IsSecret(v.Key, v.Value!);
                row.BuildTime = v.BuildTime || Detection.EnvRules.IsRailpackKey(v.Key);
            }
            app.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            // A value for an environment the move didn't add stays with the app: it reaches that environment once it's added.
            foreach (var orphan in variables.Select(v => v.Environment).Distinct(StringComparer.Ordinal).Where(n => n.Length > 0 && environments.All(e => e.Name != n)))
                left.Add($"its values for the environment {orphan} came over, but the environment didn't (it follows no branch Gitberth can follow): add {orphan} on its Environments tab");
            return left;
        }

        public async Task<string?> SitesAddressAsync(int appId, string appName, CancellationToken ct)
        {
            if (sites is null || await sites.DomainsAsync(ct) is not { Count: > 0 } under) return null;
            var name = await sites.NewNameAsync(appName, null, ct);
            if (await sites.SetAppNameAsync(appId, name, null, ct) is { } why) throw new InvalidOperationException(why);
            return Sites.SiteNames.Address(name, under[0]);
        }

        /// <summary>How long a server just set up is waited for until Gitberth can sign in to it (its first sign-ins can be refused for a moment).</summary>
        private static readonly TimeSpan SignInWait = TimeSpan.FromMinutes(2);

        public async Task<IReadOnlyList<MoveServer>> ServersAsync(CancellationToken ct)
        {
            var usable = (await servers.ListAsync(ct)).Where(s => s.Usable).ToList();
            if (usable.Count == 0) return [];
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var counts = (await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.Postgres).Select(d => d.Server).ToListAsync(ct))
                .GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            return usable.Select(s => new MoveServer(s.Container, s.Version!.Value, counts.GetValueOrDefault(s.Container),
                [.. s.Names, .. s.Addresses ?? [], .. s.Alias is { } alias ? [alias] : Array.Empty<string>()])).ToList();
        }

        public async Task<IReadOnlyList<MoveServer>> MySqlServersAsync(CancellationToken ct)
        {
            if (mysql is null) return [];
            var usable = (await mysql.ListAsync(DatabaseKind.MySql, ct)).Where(s => s.Usable).ToList();
            if (usable.Count == 0) return [];
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var counts = (await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.MySql).Select(d => d.Server).ToListAsync(ct))
                .GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            return usable.Select(s => new MoveServer(s.Container, 0, counts.GetValueOrDefault(s.Container),
                [.. s.Names, .. s.Addresses ?? [], .. s.Alias is { } alias ? [alias] : Array.Empty<string>()], DatabaseKind.MySql, s.VersionText)).ToList();
        }

        public async Task<IReadOnlyList<MoveServer>> MongoServersAsync(CancellationToken ct)
        {
            if (mongo is null) return [];
            var usable = (await mongo.ListAsync(ct)).Where(s => s.Usable).ToList();
            if (usable.Count == 0) return [];
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var counts = (await db.ManagedDatabases.AsNoTracking().Where(d => d.Kind == DatabaseKind.MongoDb).Select(d => d.Server).ToListAsync(ct))
                .GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            return usable.Select(s => new MoveServer(s.Container, 0, counts.GetValueOrDefault(s.Container),
                [.. s.Names, .. s.Addresses ?? [], .. s.Alias is { } alias ? [alias] : Array.Empty<string>()], DatabaseKind.MongoDb, s.VersionText)).ToList();
        }

        // As Settings › Databases' Create a MongoDB server (one under way is the one waited for), then until Gitberth can sign in.
        public async Task<ServerMade> NewMongoServerAsync(CancellationToken ct)
        {
            if (mongo is null) return new ServerMade(null, "Gitberth can't set up a MongoDB server from here.");
            var created = await mongo.Create().Completion;
            if (!created.Ok || created.Key is not { Length: > 0 } container) return new ServerMade(null, created.Message);
            var until = DateTime.UtcNow + SignInWait;
            while (true)
            {
                var (server, login) = await mongo.LoginAsync(container, ct);
                if (login is not null) return new ServerMade(container);
                if (DateTime.UtcNow >= until)
                    return new ServerMade(null, $"{container} was set up, but Gitberth can't use it yet: {(server?.Problem ?? "it isn't there").TrimEnd('.')}. See Settings › Databases.");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }

        // As Settings › Databases' Create a MySQL server (one under way is the one waited for), then until Gitberth can sign in.
        public async Task<ServerMade> NewMySqlServerAsync(CancellationToken ct)
        {
            if (mysql is null) return new ServerMade(null, "Gitberth can't set up a MySQL server from here.");
            var created = await mysql.Create(DatabaseKind.MySql).Completion;
            if (!created.Ok || created.Key is not { Length: > 0 } container) return new ServerMade(null, created.Message);
            var until = DateTime.UtcNow + SignInWait;
            while (true)
            {
                var (server, login) = await mysql.LoginAsync(container, ct);
                if (login is not null) return new ServerMade(container);
                if (DateTime.UtcNow >= until)
                    return new ServerMade(null, $"{container} was set up, but Gitberth can't use it yet: {(server?.Problem ?? "it isn't there").TrimEnd('.')}. See Settings › Databases.");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }

        // As Settings › Databases' Create a Postgres server (one under way is the one waited for), then until Gitberth can sign in.
        public async Task<ServerMade> NewServerAsync(CancellationToken ct)
        {
            var created = await servers.Create().Completion;
            if (!created.Ok || created.Key is not { Length: > 0 } container) return new ServerMade(null, created.Message);
            var until = DateTime.UtcNow + SignInWait;
            while (true)
            {
                var (server, login) = await servers.LoginAsync(container, ct);
                if (login is not null) return new ServerMade(container);
                if (DateTime.UtcNow >= until)
                    return new ServerMade(null, $"{container} was set up, but Gitberth can't use it yet: {(server?.Problem ?? "it isn't there").TrimEnd('.')}. See Settings › Databases.");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }

        public Task<int?> SourceVersionAsync(string url, CancellationToken ct) => databases.SourceVersionAsync(url, ct);

        // What a deploy would use of the repo's own variables on its host: their names, those with a value.
        public async Task<IReadOnlyList<string>> RepoVariablesAsync(RepoRef repo, CancellationToken ct) =>
            (await repoVariables.GetAsync(repo.AppOwner, repo.AppRepo, ct)).Variables.Where(v => v.Value.Length > 0 && !v.Secured).Select(v => v.Name)
                .Distinct(StringComparer.Ordinal).ToList();

        public Task<IReadOnlyList<GitAppVariable>> StandInAsync(StandInAsk ask, CancellationToken ct) => standIn.VariablesAsync(ask, ct);

        public async Task<RepoRef> ReadRepoAsync(string url, string? token, CancellationToken ct) => (await factory.ReadRepoAsync(url, token, ct)).Repo;

        public async Task<TokenTried> SaveTokenAsync(GitHost host, string token, CancellationToken ct)
        {
            var saved = host == GitHost.GitLab ? await tokens.SaveGitLabAsync(token, ct) : await tokens.SaveGitHubAsync(token, ct);
            return new TokenTried(saved.Ok, saved.Message);
        }

        public async Task<IReadOnlyList<string>> DeployedReposAsync(GitHost host, CancellationToken ct)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var columns = await db.Apps.AsNoTracking().Where(a => a.Source == AppSource.Git && a.Owner != "" && a.Repo != "")
                .Select(a => new { a.Owner, a.Repo }).ToListAsync(ct);
            var repos = columns.Select(a => RepoRef.Of(a.Owner, a.Repo)).Where(r => r.Host == host)
                .DistinctBy(r => r.FullName, StringComparer.OrdinalIgnoreCase).ToList();
            if (repos.Count == 0) return [];
            var instance = host == GitHost.GitLab ? await tokens.GitLabInstanceAsync(ct) : null;
            return repos.Select(r => r switch
            {
                GitHubRepoRef github => github.WebUrl,
                GitLabRepoRef gitLab => gitLab.WebUrl(instance!),
                _ => null,
            }).OfType<string>().ToList();
        }

        public Task<GitAppMade> CreateAppAsync(GitAppRequest request, CancellationToken ct) => factory.CreateAsync(request, ct);

        public Task<ImageAppMade> CreateImageAppAsync(ServiceImage service, MovedFrom from, CancellationToken ct) => images.CreateAsync(service, from, ct);

        public Task<string?> StartAsync(int appId, CancellationToken ct) => actions.StartAsync(appId);

        public async Task<int> SaveSharedAsync(SharedEdit edit, CancellationToken ct) => (await shared.SaveAsync(edit, ct)).Id;

        public Task PickSharedAsync(string appKey, int variableId, CancellationToken ct) => shared.PickAsync(appKey, variableId, true, ct);

        public Task<ReleaseSaved> SaveReleaseAsync(string appKey, string command, CancellationToken ct) => releases.SaveAsync(appKey, command, null, null, ct);

        public Task<JobOutcome> AddScheduleAsync(string appKey, JobInput input, CancellationToken ct) => jobs.AddAsync(appKey, input, ct);

        // An image's app takes its database by a recreate (it stays stopped): that ends before the move goes on with it.
        public async Task<DatabaseDone> AddDatabaseAsync(string appKey, DatabaseRequest request, CancellationToken ct)
        {
            var done = await databases.AddAsync(appKey, request, ct);
            if (done.Job is { } recreate) await recreate.Completion;
            return done;
        }

        public Task<string?> ConnectionStringAsync(int appId, int databaseId, CancellationToken ct) => databases.ConnectionStringAsync(appId, databaseId, ct);

        public Task<ImportResult> ImportAsync(int appId, int databaseId, string sourceUrl, CancellationToken ct) =>
            databases.ImportAsync(appId, databaseId, sourceUrl, replace: false, ct);

        // A new app's own variables, written before its first deploy (nothing runs with them yet). An image's app keeps them
        // in its container, changed as its Environment tab changes them (it stays stopped until its first start).
        public async Task SetVariablesAsync(int appId, IReadOnlyList<GitAppVariable> variables, CancellationToken ct)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var app = await db.Apps.Include(a => a.EnvVars).FirstOrDefaultAsync(a => a.Id == appId, ct)
                ?? throw new InvalidOperationException("The app isn't there any more.");
            if (!app.Deployed)
            {
                await SetContainerVariablesAsync(app.ContainerName, variables, ct);
                return;
            }
            SetOwn(app, variables, protector);
            await db.SaveChangesAsync(ct);
        }

        private async Task SetContainerVariablesAsync(string container, IReadOnlyList<GitAppVariable> variables, CancellationToken ct)
        {
            var view = await settings.Value.LoadAsync(container, ct) ?? throw new InvalidOperationException($"There's no app called {container}.");
            var env = view.Container.Env.Where(e => variables.All(v => v.Key != e.Key)).ToList();
            env.AddRange(variables.Select(v => new EnvSetting(v.Key, v.Value, Secret: v.Secret ?? Masking.IsSecret(v.Key, v.Value))));
            var plan = await settings.Value.PlanAsync(container, new SettingsEdit(view.ContainerId, view.Container, view.Container with { Env = env }, view.Options, view.Options), ct);
            if (plan.Lines.Count == 0) return;
            if ((plan.Blocked ?? plan.Problems.FirstOrDefault()?.Message) is { } refused) throw new InvalidOperationException(refused);
            var outcome = await settings.Value.ApplyAsync(plan, ApplyTiming.Now, ct);
            if (!outcome.Ok) throw new InvalidOperationException(outcome.Message);
            if (outcome.Job is { } recreate) await recreate.Completion;
        }

        public async Task<string?> DomainsBlockedAsync(CancellationToken ct)
        {
            if (!await domains.EnabledAsync(ct)) return "Domains are turned off: turn them on in Settings › Domains.";
            if (!await domains.TokenSavedAsync(ct)) return "Gitberth has no Cloudflare token: add one in Settings › Domains.";
            return null;
        }

        public async Task<string?> AddDomainAsync(int appId, string hostname, CancellationToken ct) => (await domains.AddAsync(appId, hostname, ct)).Error;

        public async Task<string?> RedirectAsync(int appId, string hostname, CancellationToken ct) => (await domains.SetRedirectAsync(appId, hostname, true, ct)).Error;

        public Task<string?> SetMainDomainAsync(int appId, string hostname, CancellationToken ct) => domains.SetMainAsync(appId, hostname, ct);

        public Task<int> DeployAsync(int appId, CancellationToken ct) => actions.DeployAsync(appId, DeployTrigger.Created, ct);

        public async Task<DeployNow?> DeploymentAsync(int deploymentId, CancellationToken ct) =>
            await apps.GetDeploymentAsync(deploymentId, ct) is { } dep ? new DeployNow(dep.Status, dep.Error) : null;

        // Asked as the deploy's own checks ask it (by its name on Gitberth's network from inside a container, else at its
        // address), at its health path or its root; said at its LAN address, as the app's page shows it.
        public async Task<AppAnswer> AnswerAsync(int appId, string? baseUri, CancellationToken ct)
        {
            AppDefinition? app;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
                app = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Domains).AsSplitQuery().FirstOrDefaultAsync(a => a.Id == appId, ct);
            if (app is null) return new AppAnswer(false, null, "The app isn't there any more");
            if (PortRules.WebOf(app.Ports) is null) return new AppAnswer(true, null);
            var lanHost = await apps.GetPublicHostAsync(Uri.TryCreate(baseUri, UriKind.Absolute, out _) ? baseUri! : "http://localhost/");
            var (shown, asked, inside, speaksHttp) = AnswerAt(app, await book.ForAppAsync(app, lanHost, ct), options.RunningInContainer);
            // Nowhere Gitberth can ask it from: its deploy's checks have to do.
            if (asked is null) return new AppAnswer(true, shown, Inside: inside);
            if (!speaksHttp)
            {
                var open = await AcceptsAsync(new Uri(asked), ct);
                return new AppAnswer(open, shown, open ? null : "Not reachable", inside);
            }
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, asked);
                using var response = await http.CreateClient("health").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                var (up, problem) = Uptime.UptimeChecker.Classify((int)response.StatusCode, downPage: false, null);
                return new AppAnswer(up, shown, problem, inside);
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.InvalidResponse)
            {
                // Something answers on its port, only not in HTTP/1.1 (a gRPC server, say): it's up.
                return new AppAnswer(true, shown, Inside: inside);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException && !ct.IsCancellationRequested)
            {
                return new AppAnswer(false, shown, Uptime.UptimeChecker.Classify(null, false, ex).Problem, inside);
            }
        }

        // Whether something accepts a connection at the address's host and port within 5 seconds.
        private static async Task<bool> AcceptsAsync(Uri address, CancellationToken ct)
        {
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(address.Host, address.Port, timeout.Token);
                return true;
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return false;
            }
        }

        // The code at the app's branch (its repo's default when the review gives none): a shallow clone, read, then deleted.
        public async Task<AppCode> CodeAsync(string url, string? branch, string? folder, CancellationToken ct)
        {
            var (repo, remote) = await factory.ReadRepoAsync(url, null, ct);
            var chosen = branch ?? remote.DefaultBranch ?? remote.Branches.FirstOrDefault()?.Name
                ?? throw new GitAppException("This repository has no branches yet.", GitAppRefusal.Conflict);
            var dir = Path.Combine(options.WorkDir, "movein-code-" + Guid.NewGuid().ToString("N"));
            try
            {
                await git.CloneAsync(repo, chosen, dir, null, ct);
                var dependencies = HostDrivers.DependenciesInClone(dir, folder);
                return new AppCode(HostDrivers.In(dependencies), OwnDockerfile: HostDrivers.OwnDockerfile(dir, folder), FileStore: HostDrivers.FileStoreIn(dependencies),
                    MySqlDriver: HostDrivers.MySqlDriverIn(dependencies));
            }
            finally
            {
                DeployPaths.TryDeleteDirectory(dir);
            }
        }

        public string ScheduleZone => JobSchedules.ZoneName();
    }
}

/// <summary>
/// Copies of the model, so a move works on its own and can drop its secrets without touching the page's. Each variable is
/// marked for the build as its host builds with it (<see cref="MoveVariables.AtBuild"/>): every one of Vercel's, Heroku's,
/// Render's and Railway's.
/// </summary>
internal static class MoveCopies
{
    public static MoveProject Of(MoveProject p) => new()
    {
        Host = p.Host, Id = p.Id, Name = p.Name,
        Services = p.Services.Select(s => Of(s, p.Host)).ToList(),
        Datastores = p.Datastores.Select(d => new MoveDatastore
        {
            Key = d.Key, Kind = d.Kind, Name = d.Name, Version = d.Version, Url = d.Url, Unreachable = d.Unreachable, UsedBy = d.UsedBy.ToList(), Suggested = d.Suggested,
            Pick = d.Pick, Server = d.Server,
        }).ToList(),
        Shared = p.Shared.Select(v => Of(v, p.Host)).ToList(),
        Notes = p.Notes.ToList(),
    };

    public static MoveVariable Of(MoveVariable v, HostKind host) => new()
    {
        Key = v.Key, Value = v.Value, Scope = v.Scope, Environment = v.Environment, Secret = v.Secret, BuildTime = MoveVariables.AtBuild(host, v), Unreadable = v.Unreadable,
        PointsAt = v.PointsAt, Note = v.Note, Include = v.Include, UsedBy = v.UsedBy.ToList(),
    };

    public static MoveService Of(MoveService s, HostKind host) => new()
    {
        Key = s.Key, Name = s.Name, Role = s.Role, Code = s.Code, Build = s.Build, Port = s.Port, HealthPath = s.HealthPath, ReleaseCommand = s.ReleaseCommand,
        AutoDeploy = s.AutoDeploy, WatchPaths = s.WatchPaths, IgnoredPaths = s.IgnoredPaths, MemoryMb = s.MemoryMb, Cpus = s.Cpus, Instances = s.Instances,
        Region = s.Region, PrivateHosts = s.PrivateHosts.ToList(), Variables = s.Variables.Select(v => Of(v, host)).ToList(),
        Domains = s.Domains.Select(d => new MoveDomain { Hostname = d.Hostname, Main = d.Main, RedirectTo = d.RedirectTo, Note = d.Note, Include = d.Include }).ToList(),
        Schedules = s.Schedules.ToList(), Volumes = s.Volumes.ToList(), Notes = s.Notes.ToList(), Include = s.Include, Driver = s.Driver,
        OwnDockerfile = s.OwnDockerfile, Environments = s.Environments.ToList(),
    };
}
