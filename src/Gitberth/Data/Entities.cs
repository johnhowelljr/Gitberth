using Gitberth.Apps;
using Gitberth.Network;

namespace Gitberth.Data;

// Stored by name (AppDefinition.DockerfileMode): members are only ever added at the end.
public enum DockerfileMode { Auto, Custom, Railpack }

public enum DesiredState { Running, Stopped }

// Stored as strings: values are only ever added, never renamed. Webhook: started by GitHub telling Gitberth about a push;
// Promote: a preview's commit made the production version. Hook: a deploy hook's URL was called. Recover: the keep-running
// check made an app's container again (or built it again) because it was gone. Upload: a new version of an uploaded app
// (its folder or archive) came in.
// BaseImage: a base image the running version was built from got a new build upstream, so the commit it runs is built
// again with the base images pulled (the app's Base image updates).
public enum DeployTrigger { Created, Manual, Start, ConfigChange, Rollback, Poll, Retry, Restart, Webhook, Promote, Hook, Recover, Upload, BaseImage }

// Skipped: a new commit that changed only files the app's build filters leave out, or that asked not to be deployed;
// the running version stays, and nothing was built. RollingOut: the new version passed its checks and has a share of the
// visitors (a rolling release, Deploy.RolloutState); it ends Succeeded once everyone goes to it, or RolledBack.
public enum DeployStatus { Queued, Cloning, Building, Starting, Succeeded, Failed, RolledBack, Cancelled, Skipped, RollingOut }

/// <summary>Which branches and pull requests of a Git app get a preview of their own.</summary>
public enum PreviewMode { Off, PullRequests, PullRequestsAndBranches }

/// <summary>
/// What a preview is a preview of: a branch or a pull request; or an environment that lasts (staging, qa), which follows a
/// branch, deploys on every push to it and never expires (<see cref="PreviewInfo.Environment"/>).
/// </summary>
public enum PreviewKind { Branch, PullRequest, Environment }

/// <summary>
/// Where an environment variable applies, as Vercel's environments: every deploy, only the production one (the app's own
/// container), only previews, or one environment of the app (staging: <see cref="EnvVar.Environment"/> names it). A
/// Production, Preview or environment's value wins over an All one with the same name.
/// </summary>
public enum EnvScope { All, Production, Preview, Environment }

/// <summary>What kind of database Gitberth made (or took over) for an app: file storage (an S3 bucket of its own) is one too.</summary>
public enum DatabaseKind { Postgres, Redis, Storage, MySql, MariaDb, MongoDb }

/// <summary>What each preview of a Git app gets for its database: none of its own, an empty one, or a copy of production's.</summary>
public enum PreviewDatabaseMode { Off, Empty, CopyOfProduction }

/// <summary>How much an API token (an AI agent's, a script's) may do: read, operate apps, or everything a person can.</summary>
public enum ApiAccess { Read, Operate, Admin }

/// <summary>
/// One app: a container Gitberth runs or knows. A Git app is a repo + branch (+ optional subfolder) and how its container
/// should run; any other app's settings live in its container, and the row keeps Gitberth's own data about it.
/// </summary>
public partial class AppDefinition
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Branch { get; set; } = "main";
    public string? Subdirectory { get; set; }

    /// <summary>
    /// Auto = Gitberth's detection on every deploy, else Railpack; Custom = <see cref="CustomDockerfile"/>; Railpack = always
    /// Railpack.
    /// </summary>
    public DockerfileMode DockerfileMode { get; set; } = DockerfileMode.Auto;
    public string? CustomDockerfile { get; set; }
    /// <summary>Which project to run when a .NET solution has several (relative path of the .csproj).</summary>
    public string? ProjectHint { get; set; }
    public string? DetectedKind { get; set; }
    public string? DetectedSummary { get; set; }
    /// <summary>The api/ functions detection found last time, as the Build and start card says them ("3 from api/ (Node, Python)"); null for none.</summary>
    public string? DetectedFunctions { get; set; }
    /// <summary>
    /// What the vercel.json of its last production build said about when a commit deploys by itself (its ignoreCommand and
    /// git.deploymentEnabled: <see cref="Detection.VercelGit"/>, in vercel.json's own shape); null when it said nothing. The
    /// Settings tab shows it, and previews of a branch it turns off aren't made.
    /// </summary>
    public string? VercelSwitches { get; set; }
    /// <summary>The container port detection gave last time. A port mapping still on it moves when the app's port changes.</summary>
    public int? DetectedPort { get; set; }

    public bool AutoDeploy { get; set; } = true;
    public DesiredState DesiredState { get; set; } = DesiredState.Running;
    public string RestartPolicy { get; set; } = "unless-stopped";
    public int? MemoryLimitMb { get; set; }
    public double? CpuLimit { get; set; }
    public string? HealthCheckPath { get; set; }
    /// <summary>Whether Gitberth tells the app where it runs with Vercel's variables (VERCEL_URL and friends). On unless turned off.</summary>
    public bool VercelVariables { get; set; } = true;

    public string? CurrentImage { get; set; }
    public string? CurrentCommit { get; set; }
    /// <summary>Commit of the most recent build attempt, successful or not. The watcher only retries it within RepoWatcher.ShouldRetry's limits.</summary>
    public string? LastAttemptedCommit { get; set; }
    /// <summary>Settings were saved but the running container still uses the old ones.</summary>
    public bool ConfigChangePending { get; set; }
    /// <summary>Saved changes (branch, Dockerfile, build-time variables, volumes) only take effect after a new build.</summary>
    public bool RebuildPending { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>How the app came to Gitberth: every row from before the unified apps is a Git app.</summary>
    public AppSource Source { get; set; } = AppSource.Git;
    /// <summary>
    /// The container's name when it isn't gb-&lt;slug&gt;: an Existing app's, or a Compose app's web service's member
    /// (gb-&lt;slug&gt;_&lt;service&gt;). Null for every other app Gitberth creates.
    /// </summary>
    public string? Container { get; set; }
    /// <summary>The container's ID when Gitberth last looked: a new one under the same name means it was recreated.</summary>
    public string? ContainerId { get; set; }
    /// <summary>The reference updates follow (postgres:18); null for Git apps.</summary>
    public string? ImageRef { get; set; }
    public int? RegistryId { get; set; }
    public UpdatePolicy UpdatePolicy { get; set; } = UpdatePolicy.Off;
    /// <summary>The image the app ran before its last update (an ID), for Roll back.</summary>
    public string? PreviousImage { get; set; }
    /// <summary>AppSnapshot as JSON, encrypted with SecretProtector: the settings to create the container again.</summary>
    public string? SpecProtected { get; set; }
    /// <summary>Git apps: the settings beyond the classic ones (ContainerSettings minus what has columns or rows), as JSON. Null: none.</summary>
    public string? RuntimeExtras { get; set; }
    /// <summary>Variable names marked secret, as a JSON array; null: Gitberth's own guess (EnvRules).</summary>
    public string? SecretKeys { get; set; }
    /// <summary>Shown in the menu's Pinned section.</summary>
    public bool Pinned { get; set; }

    /// <summary>
    /// Set on a preview's own row: the Git app it previews. A preview is a Git app of its own (its own slug, container,
    /// image repository, queue slot, lock, volumes and domain), kept out of the Apps list and shown on its parent's page.
    /// No foreign key: adding one would make EF Core rebuild Apps. <see cref="PreviewInfo"/> holds what it previews.
    /// </summary>
    public int? ParentAppId { get; set; }
    /// <summary>A Git app's previews: off, or for pull requests, or for pull requests and branches.</summary>
    public PreviewMode PreviewMode { get; set; } = PreviewMode.Off;
    /// <summary>How many of its previews may run at once (a home server's room); more wait until one goes.</summary>
    public int PreviewLimit { get; set; } = 3;
    /// <summary>A preview with no new commit for this many days is removed.</summary>
    public int PreviewExpiryDays { get; set; } = 7;
    /// <summary>Also preview pull requests from forks: their code is anyone's, and it's built on this server. Off unless chosen.</summary>
    public bool PreviewForks { get; set; }
    /// <summary>
    /// Previews of pull requests from forks get the app's secret variables too: its own, the shared ones that reach it, and
    /// the repo's secret ones. Off unless chosen, since a fork's code can read whatever its preview gets. An app that already
    /// previewed forks when this came (1.12) has it on, so its previews keep what they had (migration GitHostLeftovers).
    /// </summary>
    public bool PreviewForkSecrets { get; set; }
    /// <summary>
    /// Previews and environments of the repo's own branches get the app's added permissions too: capabilities beyond
    /// Docker's own, security options but no-new-privileges, kernel settings and GPUs (<see cref="Previews.PreviewCopy.Extras"/>).
    /// Off unless an Owner or Admin turns it on (<see cref="Security.Act.Host"/>), since the code on any branch that gets a
    /// preview or an environment then runs with them. A pull request from a fork never gets them.
    /// </summary>
    public bool PreviewHostAccess { get; set; }
    /// <summary>Put previews' domains behind Cloudflare Access, when it's set up. On unless turned off.</summary>
    public bool ProtectPreviews { get; set; } = true;
    /// <summary>
    /// Build filters, gitignore-style patterns one per line, relative to the repo's root: a new commit deploys by itself
    /// only when it changes a file one of these matches. Empty: any file.
    /// </summary>
    public string? WatchPaths { get; set; }
    /// <summary>Build filters: a new commit whose changed files all match one of these patterns doesn't deploy by itself.</summary>
    public string? IgnoredPaths { get; set; }
    /// <summary>
    /// Wait for checks before going live (<see cref="Deploy.ChecksGate"/> as JSON): an automatic deploy of a new commit is
    /// built, then waits for the commit's checks on its Git host (your CI) before it takes over. Null: it doesn't wait.
    /// </summary>
    public string? ChecksGate { get; set; }
    /// <summary>
    /// Rolling releases (<see cref="Deploy.RollingRelease"/> as JSON): a new version gets a share of the app's visitors for a
    /// few minutes (each stage), then everyone, or it's rolled back. Null: every deploy goes live for everyone at once.
    /// </summary>
    public string? RollingRelease { get; set; }
    /// <summary>
    /// Its firewall (<see cref="Domains.FirewallRules"/> as JSON), applied to its domains at Cloudflare through the zones'
    /// rules: countries and addresses blocked, addresses let through, a rate limit, under attack. Null: none.
    /// </summary>
    public string? Firewall { get; set; }
    /// <summary>
    /// The production branch's commit when a preview was promoted over it: production stays on the promoted commit, and the
    /// watcher doesn't deploy this one. The next new commit on the branch, or a manual deploy, clears it; so does a promote
    /// that never ran or failed (RepoWatcher.ForgetUnheldPromotionAsync).
    /// </summary>
    public string? PromotedOverCommit { get; set; }

    /// <summary>
    /// Check this app from outside the way a visitor reaches it: its main domain through Cloudflare and the tunnel, or its
    /// LAN address when it has no domain. Feeds its uptime, the status page and the down/back-up notifications. On unless
    /// turned off.
    /// </summary>
    public bool UptimeCheck { get; set; } = true;
    /// <summary>The path the uptime check asks for; "/" when unset.</summary>
    public string? UptimePath { get; set; }
    /// <summary>
    /// While the app can't be served (stopped, its container down, being replaced by a deploy, or held back because its
    /// protection can't be applied), its domains show Gitberth's down page instead of Cloudflare's error. On unless turned
    /// off.
    /// </summary>
    public bool DownPage { get; set; } = true;
    /// <summary>An optional sentence of the owner's for the down page.</summary>
    public string? DownPageMessage { get; set; }

    /// <summary>
    /// Its domains go through Gitberth's edge (Network tab, "Through Gitberth's edge"), which proxies them to it and counts
    /// their traffic. Off: the tunnel sends them straight to the app, as for an app that needs what the edge can't carry
    /// (gRPC or HTTP/2 to the app), and nothing is counted. On unless turned off.
    /// </summary>
    public bool ThroughEdge { get; set; } = true;

    /// <summary>The edge counts its visits (Network tab, "Count visits"); off, nothing is recorded for it. On unless turned off.</summary>
    public bool Analytics { get; set; } = true;

    /// <summary>
    /// Why Gitberth keeps its domains straight to it although <see cref="ThroughEdge"/> is on: a domain answered differently
    /// through the edge than straight to the app when it moved there. Cleared by its next deploy, or by turning the switch
    /// off and on again. Null while nothing holds it back.
    /// </summary>
    public string? EdgeHeld { get; set; }

    /// <summary>
    /// A Git app deployed with Compose: its Compose file's path, relative to the app's folder in the repo. Null: the repo
    /// is built into one container, as before.
    /// </summary>
    public string? ComposeFile { get; set; }
    /// <summary>An inline Compose app's (<see cref="AppSource.Compose"/>) whole Compose file, encrypted with SecretProtector.</summary>
    public string? ComposeYamlProtected { get; set; }
    /// <summary>
    /// A Compose app's web service: the member that is the app's container (its domains, LAN port, health path, logs,
    /// uptime checks and down page). Null for every other app.
    /// </summary>
    public string? WebService { get; set; }
    /// <summary>What each of a Git app's previews gets for its database: an empty one of its own unless chosen otherwise.</summary>
    public PreviewDatabaseMode PreviewDatabases { get; set; } = PreviewDatabaseMode.Empty;
    /// <summary>The template the app was installed from (its id in the catalog); null when it wasn't.</summary>
    public string? TemplateId { get; set; }

    /// <summary>A preview's own row (see <see cref="ParentAppId"/>).</summary>
    public bool IsPreview => ParentAppId is not null;

    public List<PortMapping> Ports { get; set; } = [];
    public List<EnvVar> EnvVars { get; set; } = [];
    public List<VolumeMount> Volumes { get; set; } = [];
    public List<CustomDomain> Domains { get; set; } = [];
    /// <summary>Networks the app is on besides the shared one.</summary>
    public List<AppNetwork> Networks { get; set; } = [];

    /// <summary>
    /// Its container's name: gb-&lt;slug&gt;, the name of the container an Existing app is, or a Compose app's web service's
    /// member (gb-&lt;slug&gt;_&lt;service&gt;).
    /// </summary>
    public string ContainerName => Container ?? ContainerNameFor(Slug);

    /// <summary>What containers on the shared network call it: an Existing app its container's name, any other app its slug.</summary>
    public string NetworkName => Source == AppSource.Existing ? ContainerName : Slug;

    /// <summary>
    /// Gitberth deploys it, from a repo, an uploaded folder or a Compose file it keeps, or onto a server (<see cref="OnServer"/>,
    /// wherever its image comes from): its database row is the truth for its settings, and a deploy applies them.
    /// </summary>
    public bool Deployed => Source is AppSource.Git or AppSource.Compose or AppSource.Upload || OnServer;

    /// <summary>
    /// It comes from a GitHub repo: the watcher, previews, build filters and the GitHub integration are its. An inline
    /// Compose app is deployed too, but has no repo.
    /// </summary>
    public bool FromRepo => Source == AppSource.Git;

    /// <summary>Deployed with Compose, as one app with all its services: a Git app with a Compose file, or an inline Compose app.</summary>
    public bool IsCompose => Source == AppSource.Compose || ComposeFile is not null;

    /// <summary>A Compose app's project in Docker: gb-&lt;slug&gt;.</summary>
    public string ComposeProject => Compose.ComposeNames.Project(Slug);

    public static string ContainerNameFor(string slug) => $"gb-{slug}";
    public string ImageRepository => $"gitberth/{Slug}";

    /// <summary>owner/repo, or a GitLab project's group/subgroup/project, as people read it.</summary>
    public string RepoFullName => Git.RepoRef.FullNameOf(Owner, Repo);

    // The repo's page is RepoWebUrlOn's: a GitLab app's project is on Gitberth's GitLab, whose address the caller
    // knows (Settings › GitLab).

    // ---- (builder A) any Git host: the repo's page and its host, for every kind of Git host ----
    /// <summary>
    /// The repo's page: on github.com, for a GitLab app on <paramref name="gitLabInstance"/> (Settings › GitLab), on its Forgejo
    /// or Gitea instance, or on Bitbucket; empty for a plain Git server's repo, which has no page.
    /// </summary>
    public string RepoWebUrlOn(string gitLabInstance) => Git.GitHostWords.WebUrl(Owner, Repo, gitLabInstance) ?? "";

    /// <summary>Its repo is a GitLab project's (its Owner is "gitlab:" and the namespace).</summary>
    public bool FromGitLab => Git.RepoRef.IsGitLab(Owner);

    /// <summary>Where its repo is: GitHub, GitLab, a Forgejo or Gitea instance, Bitbucket, or a plain Git server.</summary>
    public Git.GitHost RepoHost => Git.RepoRef.HostOf(Owner);
    // ---- (builder A) end ----

    // ---- [B6] shared variables ----
    /// <summary>
    /// What Gitberth last put into the app's own container from Settings › Shared variables, as JSON encrypted with
    /// SecretProtector ({"NAME": value}, and "build:NAME" for what its last build got): a deploy writes it, and so does an
    /// image app's apply. What an app should get now is compared with it to say what isn't live yet. Null: nothing yet.
    /// </summary>
    public string? SharedApplied { get; set; }
    // ---- [B6] end ----

    // ---- Engines: apps on a server ----
    /// <summary>
    /// The engine the app runs on, by its ID in Settings › Engines (a Proxmox server's: pve-1); null for the engine Gitberth
    /// itself runs on. On a server the app runs in a container of its own, at an address of its own on the LAN, with
    /// Gitberth's agent as its first process.
    /// </summary>
    public string? EngineId { get; set; }

    /// <summary>
    /// The key the app's containers on a server let Gitberth in with (their agent's), encrypted with SecretProtector: 32
    /// random bytes as hex, made at the app's first deploy to a server and kept across its deploys. Null until then.
    /// </summary>
    public string? ProtectedAgentKey { get; set; }

    /// <summary>
    /// The network card address every container of the app on a server gets (BC:24:11:XX:XX:XX, as Proxmox draws its own),
    /// drawn once at its first deploy there and never changed: the LAN's DHCP gives a card the same address each time, so a
    /// redeploy keeps the app's address. Null until then.
    /// </summary>
    public string? LanMac { get; set; }

    /// <summary>It runs on a server, rather than on the engine Gitberth itself runs on.</summary>
    public bool OnServer => EngineId is not null;
    // ---- Engines end ----

    // ---- Move in ----
    /// <summary>
    /// A Git app's build settings (<see cref="Apps.BuildSettings"/> as JSON): its install, build and start commands, output
    /// folder and the rest, used on every deploy where the repo doesn't say. A preview takes its parent's. Null: none.
    /// </summary>
    public string? BuildSettings { get; set; }

    /// <summary>Where the app was moved in from (<see cref="MoveIn.MovedFrom"/> as JSON), for its page's line; null when it wasn't.</summary>
    public string? MovedFrom { get; set; }
    // ---- Move in end ----

    // ---- Base image updates ----
    /// <summary>
    /// What happens when a base image the running version was built from (a registry tag in its Dockerfile's FROM lines,
    /// Railpack's images) gets a new build: Auto rebuilds the commit it runs with the base images pulled (in the automatic
    /// updates' hours), Notify tells (its page, the dashboard, a notification once per new build), Off does nothing. A
    /// preview follows its parent's. Tell me for every app from before it came, and for new ones unless Settings › Updates
    /// says otherwise.
    /// </summary>
    public UpdatePolicy BaseImagePolicy { get; set; } = UpdatePolicy.Notify;

    /// <summary>
    /// The base images of the image it runs, with the digest its build used (<see cref="Images.BaseImage"/> as JSON), and
    /// what was told or tried for a newer one; null until a build of it records them.
    /// </summary>
    public string? BaseImages { get; set; }
    // ---- Base image updates end ----

    /// <summary>
    /// The app's Notes tab: what somebody wrote about it and its sign-in details (<see cref="Gitberth.Notes.AppNotes"/> as
    /// JSON), encrypted with SecretProtector as a whole. Null: none. Written by <see cref="Gitberth.Notes.NotesService"/> alone.
    /// </summary>
    public string? NotesProtected { get; set; }
}

/// <summary>A port of an app: the container port, who reaches it (its Access), and the host port that leads to it when it's published.</summary>
public class PortMapping
{
    public int Id { get; set; }
    public int AppId { get; set; }
    public int ContainerPort { get; set; }
    public string Protocol { get; set; } = "tcp";
    public PortAccess Access { get; set; }
    /// <summary>Null when the port is Internal: it isn't published.</summary>
    public int? HostPort { get; set; }
    /// <summary>The one address it's published on, for Custom only; LAN and Host only have theirs (<see cref="ContainerPorts.BindAddress"/>).</summary>
    public string? HostIp { get; set; }
    /// <summary>The port Open, domains, the health URL and scheduled jobs use. At most one per app, and only a TCP one; none for a worker.</summary>
    public bool IsWeb { get; set; }
}

/// <summary>A network an app is on besides the shared one: joined live, and passed again by every deploy.</summary>
public class AppNetwork
{
    public int Id { get; set; }
    public int AppId { get; set; }
    public string Network { get; set; } = "";
    /// <summary>A name it answers to there besides its network name (its slug), like db for apps that expect one.</summary>
    public string? Alias { get; set; }
    /// <summary>Its own address on the LAN (gitberth-lan). Only the app's own container takes it, never a deploy's temporary one.</summary>
    public string? IPv4Address { get; set; }
}

/// <summary>
/// A network Gitberth joined a container it didn't deploy to. Docker forgets it when something recreates the container
/// (docker run, compose up, an image update), so Gitberth joins it again when the container starts, until it's left.
/// </summary>
public class KeptNetwork
{
    public string ContainerName { get; set; } = "";
    public string Network { get; set; } = "";
    /// <summary>A name it answers to there besides its own.</summary>
    public string? Alias { get; set; }
    /// <summary>Its own address on the LAN (gitberth-lan), pinned so it stays the same across recreates.</summary>
    public string? IPv4Address { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A port a container listens on that its image doesn't declare, noted on its Ports card. Nothing restarts for it.</summary>
public class ContainerPortNote
{
    public string ContainerName { get; set; } = "";
    public int Port { get; set; }
    public string Protocol { get; set; } = "tcp";
}

/// <summary>
/// The journal's row for one port change (<see cref="ContainerChange"/>, field for field). It never holds the container's
/// config or environment, which carry secrets.
/// </summary>
public class ContainerChangeEntry
{
    public int Id { get; set; }
    public string ContainerName { get; set; } = "";
    public string Summary { get; set; } = "";
    public string OldId { get; set; } = "";
    public string? NewId { get; set; }
    public string OldName { get; set; } = "";
    public string TempName { get; set; } = "";
    public bool WasRunning { get; set; }
    /// <summary>Docker's JSON for it: {"Name":"unless-stopped","MaximumRetryCount":0}.</summary>
    public string OldRestartPolicy { get; set; } = "";
    public ChangeStep Step { get; set; }
    public DateTime? StopAt { get; set; }
    public ChangeOutcome Outcome { get; set; }
    public int? OfflineMs { get; set; }
    public string? Error { get; set; }
    public string? Notice { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public ChangeKind Kind { get; set; } = ChangeKind.Ports;
    /// <summary>The settings it changed, by name (Env,Memory); never their values.</summary>
    public string? Fields { get; set; }
    /// <summary>The new container's restart policy as Docker's JSON, when the change sets one; null: the original's.</summary>
    public string? NewRestartPolicy { get; set; }
    /// <summary>The image before and after an update or rollback: references, or IDs when there's no tag.</summary>
    public string? ImageBefore { get; set; }
    public string? ImageAfter { get; set; }
}

/// <summary>Credentials for a registry, for pulls and update checks. The secret is encrypted with SecretProtector.</summary>
public class RegistryCredential
{
    public int Id { get; set; }
    /// <summary>docker.io, ghcr.io, registry.lan:5000: lower case, no scheme.</summary>
    public string Host { get; set; } = "";
    public string Username { get; set; } = "";
    public string ProtectedSecret { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? VerifiedAt { get; set; }
}

/// <summary>The last remote check of an image reference, shared by every app on it.</summary>
public class ImageCheck
{
    public string Reference { get; set; } = "";     // docker.io/library/postgres:18
    public string? RemoteDigest { get; set; }
    public DateTime CheckedAt { get; set; }
    public string? Error { get; set; }
    public DateTime? RetryAfter { get; set; }
}

/// <summary>Something that happened to an app, for its Activity tab. Text never holds a secret value.</summary>
public class ActivityEntry
{
    public int Id { get; set; }
    public string ContainerName { get; set; } = "";
    public int? AppId { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
    public ActivityKind Kind { get; set; }            // stored as string
    public ActivityTone Tone { get; set; }            // stored as string
    public string Text { get; set; } = "";
}

public class EnvVar
{
    public int Id { get; set; }
    public int AppId { get; set; }
    public string Key { get; set; } = "";
    /// <summary>Value encrypted with ASP.NET Core Data Protection.</summary>
    public string ProtectedValue { get; set; } = "";
    public bool IsSecret { get; set; }
    /// <summary>Also passed to the image build as a build arg (needed for VITE_*, NEXT_PUBLIC_*, ...).</summary>
    public bool BuildTime { get; set; }
    /// <summary>Which deploys get it: all, the production one, previews, or one environment. One name can have a value per scope.</summary>
    public EnvScope Scope { get; set; } = EnvScope.All;
    /// <summary>The environment it's for (staging) when <see cref="Scope"/> is Environment; empty for every other scope.</summary>
    public string Environment { get; set; } = "";
}

// ---- [B6] shared variables ----
/// <summary>
/// A variable many apps use (Settings › Shared variables): a name and a value, secret or not, passed to builds or not, and
/// for every deploy, production or previews, as an app's own variable is. Every app gets it, or only the apps that pick it
/// on their Environment tab (<see cref="Apps"/>). An app's own variable of the same name wins. One value per name and scope.
/// </summary>
public class SharedVariable
{
    public int Id { get; set; }
    public string Key { get; set; } = "";
    /// <summary>Value encrypted with SecretProtector.</summary>
    public string ProtectedValue { get; set; } = "";
    public bool IsSecret { get; set; }
    /// <summary>Also passed to builds (a Git, upload or Compose app's), as an app's build-time variable is.</summary>
    public bool BuildTime { get; set; }
    public EnvScope Scope { get; set; } = EnvScope.All;
    /// <summary>The environment it's for (every app's environment of that name) when <see cref="Scope"/> is Environment; empty otherwise.</summary>
    public string Environment { get; set; } = "";
    /// <summary>Every app gets it; false: only the apps that picked it.</summary>
    public bool EveryApp { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>The apps that picked it on their Environment tab (when it isn't every app's).</summary>
    public List<SharedVariableApp> Apps { get; set; } = [];
}

/// <summary>An app that picked a shared variable on its Environment tab. Goes with the app and with the variable.</summary>
public class SharedVariableApp
{
    public int SharedVariableId { get; set; }
    public int AppId { get; set; }
}
// ---- [B6] end ----

/// <summary>
/// What a preview previews, kept with the preview's own app row (<see cref="AppDefinition.ParentAppId"/>): a branch, or a
/// pull request and its head branch.
/// </summary>
public class PreviewInfo
{
    /// <summary>The preview's own app row.</summary>
    public int AppId { get; set; }
    /// <summary>The Git app it previews (also on the preview's row).</summary>
    public int ParentAppId { get; set; }
    public PreviewKind Kind { get; set; }
    /// <summary>The branch: the pull request's head branch for a pull request.</summary>
    public string Branch { get; set; } = "";
    public int? PullRequest { get; set; }
    /// <summary>The pull request's title, for the Previews list and the comment on it.</summary>
    public string? Title { get; set; }
    /// <summary>What a deploy fetches: refs/heads/&lt;branch&gt;, or refs/pull/&lt;n&gt;/head for a pull request.</summary>
    public string Ref { get; set; } = "";
    /// <summary>The newest commit seen on it.</summary>
    public string? HeadSha { get; set; }
    /// <summary>A pull request from a fork: someone else's code (previewed only when the app allows forks).</summary>
    public bool FromFork { get; set; }
    /// <summary>
    /// A Bitbucket pull request from a fork: the fork (workspace/slug), which its deploys fetch <see cref="Ref"/> from, since
    /// Bitbucket keeps a fork's commits in the fork only. Null for every other preview, whose commits its repo serves.
    /// </summary>
    public string? HeadRepo { get; set; }
    /// <summary>The comment on the pull request that Gitberth keeps up to date with the preview's address.</summary>
    public long? CommentId { get; set; }
    /// <summary>Its last new commit or update: it's removed after the parent's PreviewExpiryDays without one.</summary>
    public DateTime LastActivityAt { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // ---- Environments ----
    /// <summary>
    /// An environment's name (staging, qa: lower case, as its variables' scope names it); null for a preview. An environment
    /// follows <see cref="Branch"/> (or the newest of the branches <see cref="Pattern"/> matches), deploys on every push to
    /// it, and never expires.
    /// </summary>
    public string? Environment { get; set; }
    /// <summary>The branches an environment follows, as a glob (release/*): the one that got a new commit last; null: <see cref="Branch"/> only.</summary>
    public string? Pattern { get; set; }
    /// <summary>What an environment gets for its database: none of its own, an empty one, or a copy of production's; null for a preview (its parent's choice).</summary>
    public PreviewDatabaseMode? Databases { get; set; }

    /// <summary>It's an environment that lasts, not a preview.</summary>
    public bool IsEnvironment => Kind == PreviewKind.Environment;
}

public class VolumeMount
{
    public int Id { get; set; }
    public int AppId { get; set; }
    /// <summary>A short volume name (stored as gb-&lt;slug&gt;-&lt;name&gt;) or an absolute path on the Docker host.</summary>
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public bool ReadOnly { get; set; }
}

/// <summary>A domain the app is served on through the Cloudflare Tunnel on this host, like a domain on a Vercel project.</summary>
public class CustomDomain
{
    public int Id { get; set; }
    public int AppId { get; set; }
    /// <summary>Lowercase, e.g. app.example.com. A domain belongs to one app.</summary>
    public string Hostname { get; set; } = "";
    /// <summary>
    /// Taken over from a route in Cloudflare's dashboard that only sends some paths to the app. Gitberth leaves those rules
    /// as they are until someone chooses to serve every path: widening a route can expose more of an app than intended.
    /// </summary>
    public bool KeepPaths { get; set; }
    /// <summary>
    /// Where Gitberth last sent this domain in the tunnel: the service it wrote, or the one the route it took over had.
    /// It tells Gitberth's rules for the domain from anyone else's, even after the app's port changes.
    /// </summary>
    public string? Service { get; set; }
    /// <summary>
    /// Chosen on the Domains card as the app's own address: what Gitberth tells the app in VERCEL_URL and friends. With none
    /// chosen, the shortest domain is the main one, the way Vercel picks a project's production URL.
    /// </summary>
    public bool Main { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Behind Cloudflare Access: visitors sign in (an emailed code) before they reach the app.</summary>
    public bool Protected { get; set; }
    /// <summary>The Cloudflare Access application Gitberth made for it; only one Gitberth made is ever changed or removed.</summary>
    public string? AccessAppId { get; set; }
    /// <summary>
    /// Its other name redirects here (www.example.com to example.com, or example.com to www.example.com): Gitberth gives that
    /// name a DNS record and a tunnel route to its edge, which answers 308 with the path and query kept.
    /// </summary>
    public bool RedirectTwin { get; set; }
    /// <summary>Where Gitberth last sent the other name in the tunnel (its edge), like <see cref="Service"/> for the domain itself.</summary>
    public string? TwinService { get; set; }
}

/// <summary>
/// A domain taken off an app, or deleted with it, whose tunnel route and DNS record Gitberth still has to remove. Kept
/// until that's done, so a failed attempt is retried and the route is never taken over again in the meantime.
/// </summary>
public class DomainRemoval
{
    public string Hostname { get; set; } = "";
    /// <summary>Where Gitberth routed it, so only that route goes and anything else on the host stays.</summary>
    public string? Service { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Deployment
{
    public int Id { get; set; }
    public int AppId { get; set; }
    public DeployTrigger Trigger { get; set; }
    public DeployStatus Status { get; set; } = DeployStatus.Queued;
    public string? CommitSha { get; set; }
    public string? CommitMessage { get; set; }
    public string? CommitAuthor { get; set; }
    public string? ImageTag { get; set; }
    public string? Error { get; set; }
    public DateTime QueuedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    /// <summary>The Gitberth build that ran it (<see cref="BuildStamp"/>), so a failure can be retried after an update.</summary>
    public string? GitberthBuild { get; set; } = BuildStamp.Current;
    /// <summary>Why it was skipped, when <see cref="Status"/> is Skipped.</summary>
    public string? SkipReason { get; set; }
    /// <summary>The name of the deploy hook that started it, when <see cref="Trigger"/> is Hook.</summary>
    public string? HookName { get; set; }
    /// <summary>Built without the build cache: every step ran again, and the base images were pulled.</summary>
    public bool NoCache { get; set; }
    /// <summary>
    /// Who asked for it, as the audit log names them (the signed-in user, an API token, a deploy hook, GitHub's webhook),
    /// saved when it's queued so the deploy's outcome is told against the same person. Null when Gitberth started it on its
    /// own (the watcher, a schedule, startup).
    /// </summary>
    public string? RequestedBy { get; set; }
    /// <summary>A Compose app's deploy: each service's image (a JSON object, service → image), so Roll back runs them again.</summary>
    public string? Images { get; set; }

    // ---- Engines: what a deploy to a server shipped ----
    /// <summary>
    /// An app on a server's deploy: the ID (sha256:…) on this host of the image it shipped there, before Gitberth's agent was
    /// added; null for any other deploy, and for one from before Gitberth kept it. A rollback to this deploy ships exactly it.
    /// </summary>
    public string? ImageId { get; set; }

    /// <summary>
    /// An app on a server's deploy: the registry's digest (sha256:…) of the image it shipped, in the repository its tag names,
    /// read on this host from that image right after its pull; null when the image has none (a local image) or for any other
    /// deploy. The update checks compare the registry's newest digest of the app's tag with this one's.
    /// </summary>
    public string? ImageDigest { get; set; }

    // ---- Base image updates ----
    /// <summary>The base images this deploy's build used, with their digests (<see cref="Images.BaseImage"/> as JSON); null without a build.</summary>
    public string? BaseImages { get; set; }

    /// <summary>
    /// A base image update's deploy (<see cref="DeployTrigger.BaseImage"/>): the base images whose new build it was queued
    /// for, as people write them ("node:22-alpine, nginx:stable-alpine"); null for any other deploy.
    /// </summary>
    public string? RebuiltFor { get; set; }

    // ---- Wait for checks ----
    /// <summary>
    /// While the deploy, built, waits for its commit's checks before it takes over: what they are now ("Waiting for checks:
    /// build (in progress), test (queued)"); null before and after the wait, and for a deploy that doesn't wait.
    /// </summary>
    public string? WaitingFor { get; set; }

    // ---- Rolling releases ----
    /// <summary>
    /// The deploy's rolling release (<see cref="Deploy.RolloutState"/> as JSON): its stages, the stage under way and since
    /// when, and how it ended with both versions' counts; null for a deploy that went live for everyone at once.
    /// </summary>
    public string? Rollout { get; set; }

    /// <summary>What a person asked of the rolling release under way (Advance, Roll back), until the deploy takes it up.</summary>
    public Deploy.RolloutAsk? RolloutAsk { get; set; }

    /// <summary>Built, and waiting for its commit's checks before it takes over (<see cref="WaitingFor"/>).</summary>
    public bool WaitingForChecks => IsActive && WaitingFor is not null;

    public bool IsActive => Status is DeployStatus.Queued or DeployStatus.Cloning or DeployStatus.Building or DeployStatus.Starting;
    public string ShortSha => CommitSha is { Length: >= 7 } ? CommitSha[..7] : CommitSha ?? "";
}

/// <summary>
/// A secret URL that deploys an app when something calls it (a CMS, a scheduled job, CI): a Git app's branch is built
/// again from its newest commit, an image app's tag is pulled and the app updated when it moved.
/// </summary>
public class DeployHook
{
    public int Id { get; set; }
    public int AppId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>SHA-256 of the token, as lowercase hex: how a call finds its hook.</summary>
    public string TokenHash { get; set; } = "";
    /// <summary>The token, encrypted (SecretProtector), so the hook's URL can be shown again.</summary>
    public string ProtectedToken { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }
}

public class Setting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>
/// A database of an app's own that Gitberth made, or took over: a Postgres database and its role on a Postgres server
/// container, a Redis container of the app's own, or file storage: a bucket of its own on the file storage server, with a key
/// that reaches only it. Its connection URL is set in the app's <see cref="Variable"/> (file storage: S3's variables).
/// </summary>
public class ManagedDatabase
{
    public int Id { get; set; }
    public int AppId { get; set; }
    public DatabaseKind Kind { get; set; }
    /// <summary>Postgres: the server's container; Redis: the app's Redis container; file storage: gitberth-storage.</summary>
    public string Server { get; set; } = "";
    /// <summary>Postgres: the database's name; Redis: the network alias apps reach it by; file storage: its bucket.</summary>
    public string Name { get; set; } = "";
    /// <summary>Postgres: the role that owns the database; null for Redis; file storage: its key's ID (the secret is the password).</summary>
    public string? Role { get; set; }
    /// <summary>The password, encrypted with SecretProtector.</summary>
    public string ProtectedPassword { get; set; } = "";
    /// <summary>The variable its connection URL is set in (DATABASE_URL, REDIS_URL).</summary>
    public string Variable { get; set; } = "";
    /// <summary>Gitberth made it, so it may drop it when asked; false: taken over, and never dropped.</summary>
    public bool Created { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A token an AI agent (over MCP) or a script uses instead of signing in. Only its hash is kept; the token is shown once,
/// when it's made.
/// </summary>
public class ApiToken
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public ApiAccess Access { get; set; } = ApiAccess.Read;
    /// <summary>SHA-256 of the token, as lowercase hex: how a request finds its token.</summary>
    public string TokenHash { get; set; } = "";
    /// <summary>The token's first characters, to tell tokens apart without the secret.</summary>
    public string Prefix { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public string? LastUsedIp { get; set; }
    public DateTime? RevokedAt { get; set; }
    /// <summary>
    /// The user it belongs to: it never does more than they may (Security.Rights), and it goes when they're removed. Null only
    /// for a token from before users that the start-up hasn't given to the first Owner yet.
    /// </summary>
    public int? UserId { get; set; }
}
