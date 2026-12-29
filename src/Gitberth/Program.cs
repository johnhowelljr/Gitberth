using Gitberth;
using Gitberth.Agents;
using Gitberth.Apps;
using Gitberth.Components;
using Gitberth.Credentials;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Disk;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Keeper;
using Gitberth.Network;
using Gitberth.Notifications;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using MudBlazor.Services;

// ---- builder A: Gitberth's own update. --version says which version this build is (an update asks a new image when it
// has no version label); --self-update <plan> is the updater, a container of the new version that the Gitberth being
// replaced starts (UpdateGitberth): it swaps the containers, and nothing else of Gitberth runs in it.
if (args is ["--version"])
{
    Console.WriteLine(AppVersion.Number);
    return;
}
if (args is [UpdateGitberthRunner.Flag, var updatePlan])
    Environment.Exit(await UpdateGitberthRunner.RunAsync(updatePlan));
// Move in: --neon-standin is the Neon stand-in, a container of Gitberth's own image in front of a Postgres server
// (NeonStandIn makes it), and nothing else of Gitberth runs in it; --neon-standin-ensure <server> <database> <role>
// [pooled] makes sure of one from Gitberth's own container (docker exec), as a move does, and prints what an app needs.
// --reset-password [user]: a user's new password, printed once (docker exec gitberth dotnet Gitberth.dll --reset-password dana),
// the first Owner's when no name is given (--reset-admin-password, from before users, still works); the running Gitberth takes
// it in within seconds and signs every browser of that user out. Adding --two-step-off turns their two-step sign-in off too.
if (Gitberth.Security.AdminAuthService.ResetArguments(args) is { Reset: true } reset)
    Environment.Exit(await Gitberth.Security.AdminAuthService.ResetFromCommandLineAsync(reset.User, reset.TwoStepOff));
if (args is [Gitberth.Databases.NeonStandInServer.Flag])
    Environment.Exit(await Gitberth.Databases.NeonStandInServer.RunAsync());
// --kv-standin is the KV stand-in, a container of Gitberth's own image that answers Upstash's REST API (Vercel KV) in front
// of the apps' own Redis (KvStandIn makes it), and nothing else of Gitberth runs in it.
if (args is [Gitberth.Databases.KvStandInServer.Flag])
    Environment.Exit(await Gitberth.Databases.KvStandInServer.RunAsync());
// --image-front is image resizing's front (/_vercel/image, vercel.json's images), a container of Gitberth's own image that
// checks each request and has imgproxy resize the image (ImageResizer makes it), and nothing else of Gitberth runs in it.
if (args is [Gitberth.ImageResizing.ImageFrontServer.Flag])
    Environment.Exit(await Gitberth.ImageResizing.ImageFrontServer.RunAsync());
if (args is [Gitberth.Databases.NeonStandIn.EnsureFlag, var neonServer, var neonDatabase, var neonRole, .. var neonRest] && neonRest.Length <= 1)
    Environment.Exit(await Gitberth.Databases.NeonStandIn.EnsureFromCommandLineAsync(neonServer, neonDatabase, neonRole, neonRest is ["pooled"]));

var builder = WebApplication.CreateBuilder(args);

var options = GitberthOptions.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);
foreach (var dir in new[] { options.DataDir, options.KeysDir, options.LogsDir, options.WorkDir })
    Directory.CreateDirectory(dir);
// A restore's first phase staged the backup's data and restarted Gitberth: it goes in place now, before anything opens the
// database, the keys or the histories (Settings › Save and restore).
var restored = Gitberth.Backup.RestoreBoot.SwapStaged(options);
builder.Services.AddSingleton(options);
// The audit log: every change to the system, who made it and how it ended (/data/audit.db). Its writer is flushed when
// Gitberth stops: registered first among the hosted services, it's the last to stop.
builder.Services.AddSingleton<Gitberth.Audit.AuditLog>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Audit.AuditLog>());
// Save and restore's start-up work, before every other job: what a save stopped or paused is brought back, and a
// restore's second phase runs (its gate, closed from the start, holds the other jobs off until every app is back).
builder.Services.AddHostedService<Gitberth.Backup.RestoreRunner>();
builder.Services.AddSingleton<Gitberth.Audit.AuditSettings>();
// What Gitberth is about to change in Docker (DockerCli and DockerApi register it), so its own events aren't recorded as
// changes made outside Gitberth.
builder.Services.AddSingleton<Gitberth.Audit.ExpectedChanges>();
// Who acts through a page: the signed-in user and the browser's address, around everything a circuit does.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, Gitberth.Audit.AuditCircuitHandler>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddMudServices(config =>
{
    config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomRight;
    config.SnackbarConfiguration.ShowCloseIcon = true;
    config.SnackbarConfiguration.VisibleStateDuration = 4000;
    config.SnackbarConfiguration.PreventDuplicates = false;
});
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(AdminAuthService.ConfigureCookie);
// Every page and endpoint asks Rights, the one place that decides what each role may do: one policy per act, the default
// one (a bare [Authorize]) Act.See's.
builder.Services.AddGitberthRights();
// An open page checks the same every minute, so a browser left open is signed out too, not only on its next load.
builder.Services.AddScoped<AuthenticationStateProvider, StampRevalidator>();
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(options.KeysDir))
    .SetApplicationName("Gitberth");
builder.Services.AddDbContextFactory<GitberthDb>(o => o.UseSqlite($"Data Source={options.DbPath}"));
builder.Services.AddHttpClient("github", c => c.Timeout = TimeSpan.FromSeconds(15));
// Gitberth's GitLab (Settings › GitLab): gitlab.com, or a self-hosted one.
builder.Services.AddHttpClient(GitLabApi.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient("cloudflare", c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddHttpClient("health", c => c.Timeout = TimeSpan.FromSeconds(5))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("cron", c => c.Timeout = CronScheduler.RunTimeout)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
// Docker Hub's search and tags API, for New app's search and the tag picker: anonymous, as Gitberth/<version>, answers
// decompressed, never redirected; a host that doesn't answer fails in 3 seconds.
builder.Services.AddHttpClient(ImageService.HubClient, c =>
    {
        c.Timeout = TimeSpan.FromSeconds(10);
        c.DefaultRequestHeaders.UserAgent.Add(HostGates.UserAgent);
        // Answers are read through HostGates.ReadAsync's capped copy; should one ever be buffered, never past 4 MiB.
        c.MaxResponseContentBufferSize = 4 * 1024 * 1024;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(3),
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        AllowAutoRedirect = false,
    });
// A registry's own API, for New app to read an image's config before it's pulled and to list an image's tags. Its blobs
// may be served from a CDN: up to 5 redirects, which drop the Authorization header.
builder.Services.AddHttpClient(RegistryClient.ClientName, c =>
    {
        c.Timeout = TimeSpan.FromSeconds(10);
        c.DefaultRequestHeaders.UserAgent.Add(HostGates.UserAgent);
        // Answers are read through HostGates.ReadAsync's capped copy; should one ever be buffered, never past 4 MiB.
        c.MaxResponseContentBufferSize = 4 * 1024 * 1024;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(3),
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        MaxAutomaticRedirections = 5,
    });

builder.Services.AddSingleton<SecretProtector>();
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<UserAccounts>();
// Two-step sign-in, sign-ins waiting for their second step, passkeys, and signing in with Google or GitHub.
builder.Services.AddSingleton<TwoStep>();
builder.Services.AddSingleton<SignInSteps>();
builder.Services.AddSingleton<Passkeys>();
builder.Services.AddSingleton<OAuthSignIn>();
builder.Services.AddHttpClient(OAuthSignIn.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<AdminAuthService>();
builder.Services.AddSingleton<GitHubApi>();
builder.Services.AddSingleton<RepoVariables>();
builder.Services.AddSingleton<CloudflareApi>();
builder.Services.AddSingleton<TunnelLocator>();
// Gitberth's edge (gitberth-edge): vercel.json's routing on the domains of apps that serve themselves, and www redirects.
builder.Services.AddSingleton<EdgeService>();
// Every app's domains move onto the edge after a check (EdgeMoves); its public checks never follow a redirect.
builder.Services.AddHttpClient(Gitberth.Domains.EdgeMoves.ClientName, c => c.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<Gitberth.Domains.EdgeMoves>();
// What the edge counts (analytics.db): its access log followed, counted in batches, and read for the Analytics tab and agents.
builder.Services.AddSingleton<Gitberth.Analytics.AnalyticsStore>();
builder.Services.AddSingleton<Gitberth.Analytics.AnalyticsCounter>();
builder.Services.AddSingleton<Gitberth.Analytics.AnalyticsQueries>();
builder.Services.AddSingleton<DomainService>();
// Password protection (D1): Gitberth's own key, wrong passwords counted per address, and the settings, share links,
// bypass secrets and the edge's checks (answered at the marker host protect.gitberth.invalid).
builder.Services.AddSingleton<Gitberth.Protection.ProtectionKeys>();
builder.Services.AddSingleton<Gitberth.Protection.ProtectionThrottle>(_ => new Gitberth.Protection.ProtectionThrottle());
builder.Services.AddSingleton<Gitberth.Protection.ProtectionService>();
builder.Services.AddSingleton(sp => new Lazy<Gitberth.Previews.PreviewService>(sp.GetRequiredService<Gitberth.Previews.PreviewService>));
builder.Services.AddSingleton<GitClient>();
// Every call to Docker counted, by what was called and who called (Settings › System; the log at Debug, every 10 minutes).
builder.Services.AddSingleton<DockerCalls>();
builder.Services.AddHostedService<DockerCallLog>();
// This host's engine's own clients: the docker CLI, and Docker's API (below). Only the engines take them: everything else
// asks IEngines, or HomeEngine, for the engine it works on, and no face of an engine is handed out on its own. The CLI marks
// the API's list of containers stale once a command of its changes them.
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<DockerCli>(sp, sp.GetRequiredService<DockerApi>().Containers));
// Gitberth's own container, as its helpers need it: its image, and where its data folder is on the Docker host. It's on this
// host's engine.
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<SelfContainer>(sp, sp.GetRequiredService<Gitberth.Engines.HomeEngine>().Cli));
// What this host's containers reach of the host (Act.Host): asked before a change gives an app more of it, and before a
// terminal, files or a change reaches into one that has it.
builder.Services.AddSingleton<HostGuard>();
// ---- Compose apps (1.3): a repo's Compose file, or a pasted one, deployed as one app with all its services.
builder.Services.AddSingleton<Gitberth.Compose.ComposeRunner>();
builder.Services.AddSingleton<Gitberth.Compose.ComposeApps>();
builder.Services.AddSingleton<ProjectAnalyzer>();
// ---- Railpack: Railway's builder, for the projects Gitberth doesn't build itself and the apps set to it. It plans in a
// throwaway container of Gitberth's own image, and builds in gitberth-buildkit, which it starts when a build needs it.
builder.Services.AddSingleton<Gitberth.Railpack.RailpackPlanner>();
builder.Services.AddSingleton<Gitberth.Railpack.IRailpackPlanner>(sp => sp.GetRequiredService<Gitberth.Railpack.RailpackPlanner>());
builder.Services.AddSingleton<Gitberth.Railpack.RailpackBuildKit>();
builder.Services.AddSingleton<Gitberth.Railpack.IRailpackBuildKit>(sp => sp.GetRequiredService<Gitberth.Railpack.RailpackBuildKit>());
builder.Services.AddSingleton<AppLocks>();
builder.Services.AddSingleton<LiveLogHub>();
// ---- GitHub integration (1.1): what deploys tell GitHub (commit statuses, pull request comments), and instant deploys
// through GitHub's webhook. Each does nothing until a token (and, for the webhook, a host name) is set up.
builder.Services.AddSingleton<GitHubWrites>();
builder.Services.AddSingleton<GitHubIntegrationState>();
// ---- GitLab: the same for GitLab projects (statuses, a merge request's comment, the project hook, CI/CD variables),
// with GitLab's token and state of its own. GitHubReporter and WebhookKeeper report and keep hooks for both hosts.
builder.Services.AddSingleton<GitLabApi>();
builder.Services.AddSingleton<GitLabIntegrationState>();
builder.Services.AddSingleton<GitLabSettings>();
// GitHub's and GitLab's tokens saved as Settings saves them, for Settings › GitHub access and Move in's review alike.
builder.Services.AddSingleton<GitTokens>();
// ---- (builder A) any Git host: Forgejo and Gitea instances, Bitbucket and plain Git servers (Settings › Git hosts), with
// their own tokens, statuses, comments and webhooks. GitClient, GitHubReporter, WebhookKeeper, PreviewService and the
// token watch take them as optional constructor parameters.
builder.Services.AddHttpClient(GiteaApi.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient(BitbucketApi.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<Gitberth.Git.GitHostStore>();
builder.Services.AddSingleton<GitHostStates>();
builder.Services.AddSingleton<GiteaApi>();
builder.Services.AddSingleton<BitbucketApi>();
builder.Services.AddSingleton<GitHostSettings>();
builder.Services.AddSingleton<GitHostWebhookEndpoint>();
// ---- (builder A) end
builder.Services.AddSingleton<GitHubReporter>();
// ---- Notifications (1.2): failed deploys, crashes and failing health checks, by mail, Discord, Slack, ntfy or a webhook.
// Nothing is sent until Settings › Notifications has somewhere to send it.
builder.Services.AddHttpClient(NotificationSender.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<NotificationSettings>();
builder.Services.AddSingleton<IMailer, SmtpMailer>();
builder.Services.AddSingleton<NotificationSender>();
builder.Services.AddSingleton<Notifier>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Notifier>());
builder.Services.AddSingleton<DeployNotifier>();
// Every deploy is told to GitHub and to notifications, at once.
builder.Services.AddSingleton<IDeployReporter>(sp => new DeployReporters(
    [sp.GetRequiredService<GitHubReporter>(), sp.GetRequiredService<DeployNotifier>()], sp.GetRequiredService<ILogger<DeployReporters>>()));
builder.Services.AddSingleton<ContainerAlerts>();
builder.Services.AddSingleton<WebhookThrottle>();
builder.Services.AddSingleton<GitHubWebhookEndpoint>();
builder.Services.AddSingleton<GitLabWebhookEndpoint>();
builder.Services.AddSingleton<WebhookKeeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WebhookKeeper>());
// A deploy looks for its leftovers in the background loops' list of this host's containers, handed to it by name.
builder.Services.AddSingleton(WithHomeList<DeployPipeline>);
builder.Services.AddSingleton<BuildxBuilderCache>();
builder.Services.AddSingleton<BuildCache>();
builder.Services.AddSingleton<DeployQueue>();
builder.Services.AddSingleton<AppService>();
builder.Services.AddSingleton<AppActions>();
builder.Services.AddSingleton<WatchState>();
builder.Services.AddSingleton<DockerApi>();
builder.Services.AddSingleton<HealthSettings>();
builder.Services.AddSingleton<ContainerTitles>();
builder.Services.AddSingleton<StatsStore>();
builder.Services.AddSingleton<ContainerEventWatcher>();
builder.Services.AddSingleton<ContainerStatsCollector>();
builder.Services.AddSingleton<ContainerService>();
builder.Services.AddSingleton<HostScanner>();
builder.Services.AddSingleton<ContainerLocks>();
builder.Services.AddSingleton<NetworkService>();
builder.Services.AddSingleton<HostPortMap>();
builder.Services.AddSingleton<AddressBook>();
builder.Services.AddSingleton<IChangeJournal, DbChangeJournal>();
// Adding a domain can publish an app's web port: DomainService picks the port and recreates the app through these, which
// themselves depend on it, so it gets them when it first needs them.
builder.Services.AddSingleton(sp => new Lazy<HostPortMap>(sp.GetRequiredService<HostPortMap>));
builder.Services.AddSingleton(sp => new Lazy<AppActions>(sp.GetRequiredService<AppActions>));
// The engines apps run on, each reached through the same Docker-shaped faces (IDockerApi, IDockerCli, and the recreate
// engine's IContainerEngine): the home engine, the Docker (or Podman) Gitberth itself runs on, over the clients above;
// and the Proxmox servers added in Settings › Engines (the Engines table, read at start and after each change there).
// What acts on an app takes IEngines and asks it for the app's engine (For); what only ever works on this host takes the
// home engine. Its list of containers is shared by the background loops and kept while Docker's events are followed.
builder.Services.AddSingleton(sp => new Gitberth.Engines.HomeEngine(sp.GetRequiredService<DockerApi>(), sp.GetRequiredService<DockerCli>(),
    new DockerEngine(sp.GetRequiredService<DockerApi>())));
builder.Services.AddSingleton<Gitberth.Engines.EngineRegistry>();
builder.Services.AddSingleton<Gitberth.Engines.IEngines>(sp => sp.GetRequiredService<Gitberth.Engines.EngineRegistry>());
builder.Services.AddSingleton<Gitberth.Engines.EngineSettings>();
// Another engine's containers: started, stopped and restarted only on their owner's click (Apps.EngineContainerActions), and their
// events followed the way the home engine's are, so their lists are kept between changes.
builder.Services.AddSingleton<EngineContainerActions>();
builder.Services.AddSingleton<Gitberth.Engines.EngineFollower>();
// Gitberth's own apps on servers: their deploys (with the agent Gitberth's image carries), the keep-running check's starts,
// their removal and where they're reached, only ever through the containers Gitberth made for them there.
builder.Services.AddSingleton<ServerApps>();
// Moving an app from this host onto a server, its data included (Settings › General's Move to a server, move_app).
builder.Services.AddSingleton<ServerMove>();
builder.Services.AddSingleton(sp => new Lazy<ServerMove>(sp.GetRequiredService<ServerMove>));
builder.Services.AddSingleton<IAgentFiles, AgentFiles>();
// The keys of Gitberth's agents in those containers, which each server's engine reaches their logs, terminal, files and
// health with (from the database, never logged).
builder.Services.AddSingleton<Gitberth.Engines.IAgentKeys, AgentKeys>();
builder.Services.AddSingleton<HostHelpers>();
builder.Services.AddSingleton<IHostPortProbe>(sp => sp.GetRequiredService<HostHelpers>());
builder.Services.AddSingleton<ILanCheck>(sp => sp.GetRequiredService<HostHelpers>());
builder.Services.AddSingleton<IHostPortChecks, HostPortChecks>();
builder.Services.AddSingleton<INameCheck, NameCheck>();
builder.Services.AddSingleton<IContainerUsers>(sp => sp.GetRequiredService<ContainerService>());
builder.Services.AddSingleton<PortChanger>();
// ContainerService asks PortChanger before a start, and PortChanger asks ContainerService who uses a container, so
// ContainerService gets it when it first needs it.
builder.Services.AddSingleton(sp => new Lazy<PortChanger>(sp.GetRequiredService<PortChanger>));
// Settings for every app: live changes (docker update) and the health URL a recreate checks reach the engine through
// PortChanger's optional parameters.
builder.Services.AddSingleton<ContainerUpdater>();
builder.Services.AddSingleton<IHealthProbe, HealthProbe>();
// Every app, rows and live containers, as one list; and what happened to each.
builder.Services.AddSingleton<ActivityLog>();
builder.Services.AddSingleton<AppCatalog>();
builder.Services.AddSingleton<AppSettingsService>();
// Save and restore (Settings › Save and restore): one compressed, encrypted file with everything this host runs, restored
// onto a fresh install in two phases around a restart. While a restore runs, the background jobs hold off (RestoreGate).
builder.Services.AddSingleton(_ => new Gitberth.Backup.RestoreGate(options));
builder.Services.AddSingleton<Gitberth.Backup.BackupService>();
builder.Services.AddSingleton<Gitberth.Backup.IBackupService>(sp => sp.GetRequiredService<Gitberth.Backup.BackupService>());
builder.Services.AddSingleton<Gitberth.Backup.RestoreService>();
builder.Services.AddSingleton<Gitberth.Backup.IRestoreService>(sp => sp.GetRequiredService<Gitberth.Backup.RestoreService>());
// ---- builder A: automatic backups, on a schedule, to a folder on the host, an SMB share or an S3-compatible bucket,
// sealed to a key pair (Settings › Save and restore › Automatic backups).
builder.Services.AddHttpClient(Gitberth.Backup.S3Client.ClientName, c => c.Timeout = TimeSpan.FromMinutes(30));
builder.Services.AddSingleton<Gitberth.Backup.AutoDestinations>();
builder.Services.AddSingleton<Gitberth.Backup.AutoBackups>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Backup.AutoBackups>());
// Images, registries and updates (through the Engine API: pulls, /distribution and /auth; New app also reads an image's
// config from its registry before it's pulled), and new apps from any source.
builder.Services.AddSingleton<RegistryService>();
builder.Services.AddSingleton<ImageService>();
builder.Services.AddSingleton<UpdateService>();
builder.Services.AddSingleton<IHookUpdates>(sp => sp.GetRequiredService<UpdateService>());
// ---- builder A: Gitberth's own updates (Settings › Updates › Gitberth): its newest release every 6 hours, Update now and
// the updater, and how the last update ended.
builder.Services.AddSingleton<UpdateGitberth>();
builder.Services.AddSingleton<UpdateLooks>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateGitberth>());
builder.Services.AddSingleton<AppCreator>();
// ---- Move in, the page and the mover (1c1): the factory create_app and Move in make a repo's apps with, and the mover
// the Move in page starts (apps/move-in). It reads the hosts through every IMoveSource registered (the hosts' own block).
builder.Services.AddSingleton<GitAppFactory>();
// What the move asks once a database an app reaches with its old host's own driver (Neon's) is made here: the Neon
// stand-in, which makes its server's stand-in and points the app's variables at it (ComesUp.StandsIn says so on the review).
builder.Services.AddSingleton<Gitberth.MoveIn.IHostDriverStandIn, Gitberth.MoveIn.NeonDriverStandIn>();
builder.Services.AddSingleton<Gitberth.MoveIn.MoveInService>();
// Settings › Features: the hosts Move in offers, each off until turned on.
builder.Services.AddSingleton<Gitberth.MoveIn.MoveInFeatures>();
// A repository (no host, no token): its host files read as the hosts' sources read their APIs.
builder.Services.AddSingleton<Gitberth.MoveIn.RepoSource>();
builder.Services.AddSingleton<Gitberth.MoveIn.IMoveSource>(sp => sp.GetRequiredService<Gitberth.MoveIn.RepoSource>());
// ---- Move in, the page and the mover: end.
// ---- Builder B: uploaded folders as apps (B6), release and scheduled commands (B2), terminal, files and config files (B3).
builder.Services.AddSingleton<UploadStore>();
builder.Services.AddSingleton<UploadApps>();
builder.Services.AddSingleton<Gitberth.Sites.ISitesEdge, Gitberth.Sites.SitesEdge>();
builder.Services.AddSingleton<Gitberth.Sites.SiteService>();
// The theme (Settings › Appearance), read for each page App.razor serves.
builder.Services.AddSingleton<ThemeService>();
// Release commands run before a new version takes over (the pipeline's, the change engine's); scheduled commands run on
// their schedules. Both adopt a container Gitberth keeps nothing about yet, through the catalog, when first set.
builder.Services.AddSingleton(sp => new Lazy<AppCatalog>(sp.GetRequiredService<AppCatalog>));
builder.Services.AddSingleton<Gitberth.Deploy.OneOffRunner>();
builder.Services.AddSingleton<Gitberth.Deploy.IgnoredBuildStep>();
// Wait for checks before going live: a built deploy reads its commit's checks on its Git host until they pass.
builder.Services.AddSingleton<Gitberth.Deploy.ICommitChecks, Gitberth.Deploy.CommitChecks>();
builder.Services.AddSingleton<Gitberth.Deploy.ChecksWaiter>();
builder.Services.AddSingleton<Gitberth.Deploy.VolumeKeeper>();
builder.Services.AddSingleton<Gitberth.Deploy.ReleaseCommands>();
builder.Services.AddSingleton(sp => new Lazy<Gitberth.Deploy.ReleaseCommands>(sp.GetRequiredService<Gitberth.Deploy.ReleaseCommands>));
builder.Services.AddSingleton<Gitberth.Deploy.CommandJobs>();
builder.Services.AddHostedService<Gitberth.Deploy.CommandScheduler>();
// An app's terminal and files in the browser, with one-time tickets for the terminal's WebSocket and the files' downloads
// and uploads; and the config files Gitberth keeps for an app and mounts into it.
builder.Services.AddSingleton<Gitberth.Workbench.WorkbenchTickets>(_ => new Gitberth.Workbench.WorkbenchTickets());
builder.Services.AddSingleton<Gitberth.Workbench.TerminalSessions>();
builder.Services.AddSingleton<Gitberth.Workbench.AppFiles>();
// The files helpers a Gitberth that stopped left behind go at the start, and this run's at its stop.
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Workbench.AppFiles>());
builder.Services.AddSingleton<Gitberth.Workbench.ConfigFiles>();
// ---- end of builder B's registrations.
// ---- [builder B, logs that last] Every container's output kept by app (/data/logs.db), an app's Logs tab › History,
// Settings › Logs, and copies sent to Loki, syslog or any URL. Destinations' answers are never followed elsewhere.
builder.Services.AddHttpClient(Gitberth.Logs.LogShipper.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<Gitberth.Logs.LogStore>();
builder.Services.AddSingleton<Gitberth.Logs.LogSettings>();
builder.Services.AddSingleton<Gitberth.Logs.LogShipper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Logs.LogShipper>());
// An app's Notes tab; what its containers print about signing in at their start is saved there.
builder.Services.AddSingleton<Gitberth.Notes.NotesService>();
builder.Services.AddSingleton<Gitberth.Notes.SignInWatcher>();
builder.Services.AddSingleton<Gitberth.Logs.LogCollector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Logs.LogCollector>());
// ---- end of logs that last.
// ---- [B6] Shared variables (Settings › Shared variables): values many apps use, which every deploy sets beside the app's
// own and any other app's Apply puts in its container through the change engine.
builder.Services.AddSingleton<Gitberth.SharedVariables.SharedStore>();
builder.Services.AddSingleton<Gitberth.SharedVariables.SharedVariableService>();
// ---- [B6] end.
// Deploy hooks (1.2): secret URLs that build a Git app again or update an image app, for a CMS, a scheduled job or CI.
builder.Services.AddSingleton<DeployHooks>();
builder.Services.AddSingleton<DeployHookEndpoint>();
// AppActions starts, stops and removes any app through ContainerService and applies a non-Git app's ports through
// AppSettingsService, which both depend on it; the catalog's update badges come from UpdateService, which depends on the
// catalog. Each gets the other when it first needs it.
builder.Services.AddSingleton(sp => new Lazy<ContainerService>(sp.GetRequiredService<ContainerService>));
builder.Services.AddSingleton(sp => new Lazy<AppSettingsService>(sp.GetRequiredService<AppSettingsService>));
builder.Services.AddSingleton(sp => new Lazy<UpdateService>(sp.GetRequiredService<UpdateService>));
builder.Services.AddSingleton<NetworkKeeper>();
builder.Services.AddSingleton<ContainerPortNotes>();
// Own LAN addresses: the block in Settings, gitberth-lan, and each container's address on it.
builder.Services.AddSingleton<LanAddresses>();
builder.Services.AddSingleton<CronScheduler>();
builder.Services.AddSingleton<RestartSchedules>();
builder.Services.AddSingleton<RestartScheduler>();
// Preview deployments: a Git app's branches and pull requests as apps of their own (the repo watcher drives them).
builder.Services.AddSingleton<GitHubPulls>();
// Shared by PreviewService and AppActions: deleting an app never races a watcher pass that would make its previews again.
builder.Services.AddSingleton<Gitberth.Previews.PreviewGate>();
builder.Services.AddSingleton<Gitberth.Previews.PreviewService>();
builder.Services.AddSingleton<Gitberth.Previews.EnvironmentActions>();
// ---- Databases (1.3): an app's own Postgres database or Redis, made from its page, and each preview's own ----
// The Postgres servers (Settings › Databases), which can set one up as an app; an app's databases, which its deploys set and
// AppActions lets go of with it (each comes to the other when first needed).
builder.Services.AddSingleton(sp => new Lazy<ImageService>(sp.GetRequiredService<ImageService>));
builder.Services.AddSingleton(sp => new Lazy<AppCreator>(sp.GetRequiredService<AppCreator>));
builder.Services.AddSingleton<Gitberth.Databases.DatabaseServers>();
// The MySQL and MariaDB servers (Settings › Databases), which can set one up as an app, as the Postgres ones.
builder.Services.AddSingleton<Gitberth.Databases.MySqlServers>();
// The MongoDB servers (Settings › Databases), which can set one up as an app too.
builder.Services.AddSingleton<Gitberth.Databases.MongoServers>();
// Move in: the Neon stand-ins, for apps whose code reaches their copied database with Neon's own driver; their local CA
// (kept in /data); and their keeper, which makes each again when it should and removes one no database goes through.
builder.Services.AddSingleton<Gitberth.Databases.NeonCertificates>();
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Gitberth.Databases.NeonStandIn>(sp, sp.GetRequiredService<Gitberth.Engines.HomeEngine>().Cli));
builder.Services.AddHostedService<Gitberth.Databases.NeonStandInKeeper>();
// The KV stand-in: Upstash's REST API in front of each app's own Redis, so Vercel KV's code runs unchanged; its keeper makes
// it again after an update or a restore, and removes it when no app has a Redis.
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Gitberth.Databases.KvStandIn>(sp, sp.GetRequiredService<Gitberth.Engines.HomeEngine>().Cli));
builder.Services.AddHostedService<Gitberth.Databases.KvStandInKeeper>();
// Once after the update: MySQL and MariaDB grants that named an app's database as a pattern name it alone.
builder.Services.AddHostedService<Gitberth.Databases.MySqlGrantsOnce>();
// Image resizing at /_vercel/image (vercel.json's images): its front and imgproxy, made with such an app's deploy; their
// keeper makes them again after an update, and removes them when no app needs them.
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Gitberth.ImageResizing.ImageResizer>(sp, sp.GetRequiredService<Gitberth.Engines.HomeEngine>().Cli));
builder.Services.AddHostedService<Gitberth.ImageResizing.ImageResizerKeeper>();
// File storage: one S3-compatible server (gitberth-storage) where each app with file storage has a bucket of its own; it's
// published at this host's LAN address (presigned URLs open in a browser), and its keeper keeps it up while apps have it.
builder.Services.AddHttpClient(Gitberth.Databases.StorageServer.ClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton(sp => new Gitberth.Databases.StorageServer(
    sp.GetRequiredService<Gitberth.Engines.HomeEngine>().Cli, sp.GetRequiredService<GitberthOptions>(), sp.GetRequiredService<Gitberth.Security.SecretProtector>(),
    sp.GetRequiredService<ILogger<Gitberth.Databases.StorageServer>>(), sp.GetRequiredService<IDbContextFactory<GitberthDb>>(),
    lanAddress: ct => sp.GetRequiredService<IHostPortChecks>().LanAddressAsync(ct),
    bindIp: ct => sp.GetRequiredService<IHostPortChecks>().LanHostIpAsync(ct),
    suggestPort: (port, ct) => sp.GetRequiredService<HostPortMap>().SuggestAsync(port, "tcp", null, [], ct),
    http: sp.GetRequiredService<IHttpClientFactory>()));
builder.Services.AddHostedService<Gitberth.Databases.StorageServerKeeper>();
builder.Services.AddSingleton<Gitberth.Databases.DatabaseService>();
builder.Services.AddSingleton<Gitberth.Diagnosis.AppDoctor>();
builder.Services.AddSingleton(sp => new Lazy<Gitberth.Databases.DatabaseService>(sp.GetRequiredService<Gitberth.Databases.DatabaseService>));
// Uploaded dumps no import came for, at startup and on a timer (not only by the next upload).
builder.Services.AddHostedService<Gitberth.Databases.DumpSweeper>();
// ---- App templates (1.3): a gallery of self-hosted apps, each installed as a Compose app with its databases, secrets and domain.
builder.Services.AddSingleton(_ => Gitberth.Templates.TemplateCatalog.Bundled);
builder.Services.AddSingleton<Gitberth.Templates.TemplateInstaller>();
// Where a template's app is reached (APP_URL…), as each of its deploys tells it.
builder.Services.AddSingleton<Gitberth.Templates.TemplateBuiltIns>();
// ---- Move in: each host's source, reading its projects with the owner's token (a typed client: the host's API, 30 s,
// Gitberth/<version>, nothing logged). One line per host.
Gitberth.MoveIn.Hosts.MoveSources.AddMoveSource<Gitberth.MoveIn.Hosts.VercelSource>(builder.Services, Gitberth.MoveIn.Hosts.VercelSource.ApiBase);
Gitberth.MoveIn.Hosts.MoveSources.AddMoveSource<Gitberth.MoveIn.Hosts.HerokuSource>(builder.Services, Gitberth.MoveIn.Hosts.HerokuSource.ApiBase);
Gitberth.MoveIn.Hosts.MoveSources.AddMoveSource<Gitberth.MoveIn.Hosts.NetlifySource>(builder.Services, Gitberth.MoveIn.Hosts.NetlifySource.ApiBase);
Gitberth.MoveIn.Hosts.MoveSources.AddMoveSource<Gitberth.MoveIn.Hosts.RenderSource>(builder.Services, Gitberth.MoveIn.Hosts.RenderSource.ApiBase);
Gitberth.MoveIn.Hosts.MoveSources.AddMoveSource<Gitberth.MoveIn.Hosts.RailwaySource>(builder.Services, Gitberth.MoveIn.Hosts.RailwaySource.ApiBase);
Gitberth.MoveIn.Hosts.MoveSources.AddMoveSource<Gitberth.MoveIn.Hosts.FlySource>(builder.Services, Gitberth.MoveIn.Hosts.FlySource.ApiBase);
// ---- Move in: end of the hosts.
// ---- Uptime checks, the status page and the down page (1.3) ----
// Which apps' domains show the down page (DownWatcher decides, a deploy's swap too), read by every domain sync.
builder.Services.AddSingleton<DownStates>();
builder.Services.AddSingleton(WithHomeList<DownWatcher>);
// Each app checked from outside, the way a visitor reaches it; the history in /data/uptime.db.
builder.Services.AddSingleton<Gitberth.Uptime.UptimeCertificates>();
builder.Services.AddHttpClient(Gitberth.Uptime.UptimeChecker.ClientName, c => c.Timeout = Gitberth.Uptime.UptimeChecker.Timeout)
    .ConfigurePrimaryHttpMessageHandler(sp => Gitberth.Uptime.UptimeChecker.Handler(sp.GetRequiredService<Gitberth.Uptime.UptimeCertificates>(),
        sp.GetRequiredService<GitberthOptions>().UptimeConnectTo));
builder.Services.AddSingleton<Gitberth.Uptime.UptimeChecker>();
builder.Services.AddSingleton<Gitberth.Uptime.UptimeStore>();
builder.Services.AddSingleton<Gitberth.Uptime.UptimeMonitor>();
builder.Services.AddSingleton<Gitberth.Uptime.UptimeSettings>();
// The public pages (the down page and the status page): the only thing a marker host is ever answered with.
builder.Services.AddSingleton<Gitberth.Public.StatusPage>();
builder.Services.AddSingleton<Gitberth.Public.PublicPages>();
builder.Services.AddSingleton<Gitberth.Guests.GuestPasses>();
builder.Services.AddHostedService<Gitberth.Guests.GuestKeeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Uptime.UptimeMonitor>());
// One instance, as a service too: the keep-running check (AddAppKeeper) waits for StartupTasks' own recovery to be done.
builder.Services.AddSingleton<StartupTasks>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StartupTasks>());
// Before the event watcher, so they hear its first starts.
builder.Services.AddHostedService(sp => sp.GetRequiredService<DownWatcher>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<NetworkKeeper>());
builder.Services.AddHostedService<AppSync>();
builder.Services.AddHostedService<UpdateWatcher>();
builder.Services.AddHostedService<PortChangeWatcher>();
builder.Services.AddHostedService<RepoWatcher>();
// What a sync couldn't finish (the tunnel, a removed domain's route or DNS record, a protected domain not behind
// Cloudflare Access yet, an Access application Cloudflare couldn't remove for the moment): tried again every 15 minutes.
builder.Services.AddHostedService<RemovalRetry>();
builder.Services.AddHostedService<Gitberth.Analytics.EdgeLogFollower>();
// The alert after a deploy: its first 10 minutes' server errors against the hour before (Settings › Notifications, the app's banner).
builder.Services.AddSingleton<Gitberth.Analytics.DeployErrorAlerts>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Analytics.DeployErrorAlerts>());
// The rewrites' other sites, looked up and checked by Gitberth (public addresses alone), and again every few minutes.
builder.Services.AddSingleton<Gitberth.Domains.RewriteTargets>();
builder.Services.AddHostedService<Gitberth.Domains.RewriteRecheck>();
// The static sites' rewrites to other sites: their checked addresses written into each site's own nginx.
builder.Services.AddHostedService<Gitberth.Domains.StaticProxies>();
builder.Services.AddHostedService<Gitberth.Sites.SiteKeeper>();
// Before the event watcher, so it hears the watcher's first events.
builder.Services.AddHostedService(sp => sp.GetRequiredService<ContainerAlerts>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ContainerEventWatcher>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Engines.EngineFollower>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ContainerStatsCollector>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<CronScheduler>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<RestartScheduler>());
// The audit log's daily prune, and its own follow of Docker's events for changes made outside Gitberth.
builder.Services.AddHostedService<Gitberth.Audit.AuditMaintenance>();
builder.Services.AddHostedService<Gitberth.Audit.OutsideChanges>();
// ---- AI agents and the HTTP API (1.3): API tokens (Settings › AI agents and API), the MCP server at /mcp and the same tools
// at /api/v1, each tool calling the service the UI calls.
builder.Services.AddGitberthAgents();
// ---- Help (1.4): the docs, built in (/help), and the tips on the UI's labels, both read from the assembly once.
builder.Services.AddSingleton(_ => Gitberth.Help.HelpDocs.Bundled);
builder.Services.AddSingleton(_ => Gitberth.Help.TipCatalog.Bundled);
// ---- Stability: what needs someone's attention (the dashboard's banners, the top bar's pill, get_health), then each job
// that keeps items there, registered by its own folder: apps that should run brought back (Keeper), Docker's disk kept
// from filling up (Disk), and the tokens Gitberth uses watched before they expire (Credentials).
builder.Services.AddSingleton<AttentionBoard>();
// ---- builder A: health alerts (Settings › Health alerts, each app's own), and the rules unhealthy restarts follow.
builder.Services.AddSingleton<Gitberth.Health.HealthRules>();
builder.Services.AddSingleton<Gitberth.Health.ResourceAlerts>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gitberth.Health.ResourceAlerts>());
builder.Services.AddAppKeeper();
builder.Services.AddDiskCare();
builder.Services.AddCredentialWatch();

// What takes the background loops' list of this host's containers (HomeEngine.Containers) as an optional parameter: it's
// given that list by name, since no list of an engine's is handed out on its own.
static T WithHomeList<T>(IServiceProvider sp) where T : notnull =>
    ActivatorUtilities.CreateInstance<T>(sp, sp.GetRequiredService<Gitberth.Engines.HomeEngine>().Containers);

var app = builder.Build();
if (restored is not null) app.Logger.LogWarning("Restore: {Restored}", restored);

await using (var db = await app.Services.GetRequiredService<IDbContextFactory<GitberthDb>>().CreateDbContextAsync())
{
    await db.Database.MigrateAsync();
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
}
await app.Services.GetRequiredService<AdminAuthService>().EnsureAdminPasswordAsync();
await app.Services.GetRequiredService<HealthSettings>().LoadAsync();
await app.Services.GetRequiredService<Gitberth.Health.HealthRules>().LoadAsync();  // builder A: health alerts' and restarts' rules
await app.Services.GetRequiredService<ContainerTitles>().LoadAsync();
await app.Services.GetRequiredService<RestartSchedules>().LoadAsync();
await app.Services.GetRequiredService<NotificationSettings>().LoadAsync();
await app.Services.GetRequiredService<Gitberth.Audit.AuditSettings>().LoadAsync();
await app.Services.GetRequiredService<Gitberth.Logs.LogSettings>().LoadAsync();  // [builder B, logs that last]
await app.Services.GetRequiredService<Gitberth.Engines.EngineRegistry>().LoadAsync();  // the Proxmox servers, from the Engines table

// The docs and the tips are part of the build: what's wrong with them stops a developer's Gitberth at once (the unit tests
// hold them to the same), and a release says it in the log and shows what it can.
{
    var help = app.Services.GetRequiredService<Gitberth.Help.HelpDocs>();
    var problems = help.Problems.Concat(app.Services.GetRequiredService<Gitberth.Help.TipCatalog>().Check(help)).ToList();
    Gitberth.Help.HelpProblems.Report(problems, app.Environment.IsDevelopment(), app.Logger);
    // Report stops a Development Gitberth with every problem, and otherwise logs each one as a warning. The help and the
    // tips Gitberth ships have none (the unit tests hold them to that), so neither happens with them: Report's own tests
    // give it some.
}

// The end-to-end rig's shorter waits, before any background job starts. An install never sets them: see TestTimings.
if (options.TestTimings is { } testTimings)
{
    testTimings.Apply(app.Services);
    app.Logger.LogWarning("{Variable} is set ({Timings}): Gitberth runs with shorter waits, for its end-to-end rig only.",
        TestTimings.Variable, testTimings);
}

// Before all: every response is never framed, and sends no Referer to other sites (a response with a policy of its own
// replaces these).
app.Use(Gitberth.Security.UiHeaders.Middleware);
// The very first to answer: a request for one of Gitberth's marker hosts (a tunnel rule's httpHostHeader under gitberth.invalid) is
// answered with a public page (a domain's down page, the status page) or a bare 404, and goes no further. Nothing else of
// Gitberth's (sign-in, Blazor, the hooks, static files, the "not found" page) ever answers one.
app.Use(Gitberth.Public.PublicPages.Middleware);
// The Docker calls a request makes (a page's, the API's) count as the web's.
app.Use(DockerCalls.Middleware);

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
// An upload's form that doesn't read is the client's 400, never the error page.
app.Use(Gitberth.Security.UiHeaders.MalformedUploads);
// /mcp and /api answer their own status codes and JSON (never the "not found" page), and refuse browser pages (an Origin header).
app.Use(Gitberth.Agents.AgentPaths.Middleware);

// Explicit (instead of the implicit ones at the top of the pipeline) so re-executed
// status-code pages like /not-found also pass through authorization.
app.UseAuthentication();
app.UseAuthorization();
// What an API token changes is the token's in the audit log, and asked of its user's role.
app.Use(Gitberth.Agents.AgentPaths.ActorMiddleware);
// What a signed-in person's request changes is asked of their role (Rights.Acting).
app.Use(UserAccounts.Middleware);
app.UseAntiforgery();
// The UI's live connection (/_blazor) answers Gitberth's own pages only: another site's page (an app on another port of
// this host, a site under a guest pass's domain) is refused, though the browser sends the sign-in's cookie with it.
app.Use(Gitberth.Security.LiveConnectionOrigin.Middleware);
// The sign-in's key on the live connection and a backup's upload: a copy of the cookie alone opens nothing.
app.Use(Gitberth.Security.LiveKey.Middleware);
// [builder B, B3] The terminal's WebSocket (/terminal): it checks the sign-in, its Origin and its one-time ticket itself.
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Every endpoint besides the pages, each asking Rights for its act (or anonymous on purpose): GitberthEndpoints.
GitberthEndpoints.Map(app);

app.Run();
