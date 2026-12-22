using Gitberth.Apps;
using Gitberth.Data;

namespace Gitberth.MoveIn;

// Move in: the apps of a project on another host (Vercel, Netlify, Heroku, Render, Railway, Fly.io), or the ones a
// repository's host files describe, become Gitberth apps. Every host fills the same model; the Move in page shows it,
// the owner changes what they want, and MoveInService makes it. Nothing in this file is one host's.

/// <summary>Where apps move in from: a hosting service, or a repository read without a token (its host files).</summary>
public enum HostKind { Vercel, Netlify, Heroku, Render, Railway, Fly, Repo }

/// <summary>
/// What the owner gave to reach a host: its token and the team (workspace, organization, account) picked. Kept in memory
/// only while the move is planned and made: never saved, never logged, never shown.
/// </summary>
public sealed record HostAccess(HostKind Host, string Token, string? Team = null)
{
    /// <summary>Never the token, should this end up in a log or an exception's message.</summary>
    public override string ToString() => $"HostAccess {{ Host = {Host}, Team = {Team ?? "-"} }}";
}

/// <summary>A team, workspace, organization or account the token reaches, for the owner to pick.</summary>
public sealed record HostTeam(string Id, string Name);

/// <summary>A project on the host as the pick list shows it: its name, its repo, what it runs, when it last changed.</summary>
public sealed record RemoteProject(string Id, string Name, string? Repo = null, string? Detail = null, DateTime? Updated = null);

/// <summary>
/// The host said no: a wrong or expired token, a missing permission, a project gone, too many requests. Its message is
/// written for the owner (never the token, never the host's raw body).
/// </summary>
public sealed class HostRefusedException(string message, bool tokenProblem = false) : Exception(message)
{
    /// <summary>The token itself is the problem (wrong, expired, not allowed): the page asks for another.</summary>
    public bool TokenProblem { get; } = tokenProblem;
}

/// <summary>
/// One host's reading of its projects into the shared model. A source only reads: it never builds, starts, runs or changes
/// anything on the host (the owner: copying a project out must not rebuild anything there). The one command it runs is env,
/// in a Fly.io machine that's already running, to read the secrets Fly shows nowhere else.
/// </summary>
public interface IMoveSource
{
    HostKind Host { get; }
    /// <summary>The host's name as the page shows it: Vercel, Fly.io.</summary>
    string Name { get; }
    /// <summary>Where the owner makes a token (null for a repository, which needs none).</summary>
    string? TokenPage { get; }
    /// <summary>A sentence on the token: what kind, what it must be allowed to read.</summary>
    string TokenHelp { get; }
    /// <summary>The teams the token reaches; empty when there's nothing to pick (the token's own account).</summary>
    Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default);
    /// <summary>The projects in the team picked (<see cref="HostAccess.Team"/>), every page of them.</summary>
    Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default);
    /// <summary>One project, read whole: its services, databases, shared variables, and what can't come over.</summary>
    Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default);
}

/// <summary>What a service is: it decides whether the app gets a domain and a port, or runs only on its schedule.</summary>
public enum ServiceRole
{
    /// <summary>A built site served as files.</summary>
    Static,
    /// <summary>A web app with a port and domains.</summary>
    Web,
    /// <summary>A web app only other apps reach: a port, no domain (Render's private services, Fly apps without a public IP).</summary>
    Private,
    /// <summary>Runs all the time with no port (a queue worker, a bot).</summary>
    Worker,
    /// <summary>Runs its command on a schedule and stops: a scheduled command of the app with the same code.</summary>
    Cron,
}

/// <summary>Where a service's code is: a repo (branch, folder) or an image. Neither: the host doesn't say, and the review asks.</summary>
public sealed record MoveCode(string? RepoUrl, string? Branch = null, string? Folder = null, string? Image = null)
{
    /// <summary>The host doesn't know the repo (Fly.io; Heroku without its GitHub link): the owner gives it on the review.</summary>
    public bool NeedsRepo => string.IsNullOrWhiteSpace(RepoUrl) && string.IsNullOrWhiteSpace(Image);
}

/// <summary>A variable as it comes over. The review can fill in a value the host never shows again.</summary>
public sealed class MoveVariable
{
    public required string Key { get; init; }
    /// <summary>Its value; null when <see cref="Unreadable"/> (the owner types it, or it's left out).</summary>
    public string? Value { get; set; }
    public EnvScope Scope { get; init; } = EnvScope.All;
    /// <summary>The environment it's for (staging), when <see cref="Scope"/> is Environment: one of the service's <see cref="MoveService.Environments"/>.</summary>
    public string Environment { get; init; } = "";
    public bool Secret { get; init; }
    /// <summary>Passed to the build as well (NEXT_PUBLIC_*, VITE_*…), when the host says so or the name says so.</summary>
    public bool BuildTime { get; init; }
    /// <summary>The host never shows this value again (Vercel's Secret ones, Fly's secrets, Netlify's secret ones).</summary>
    public bool Unreadable { get; init; }
    /// <summary>
    /// The datastore (its <see cref="MoveDatastore.Key"/>) or service (its <see cref="MoveService.Key"/>) the value points
    /// at: a database moved here gets the new address, a service's private name becomes its app's name on Gitberth's network.
    /// </summary>
    public string? PointsAt { get; init; }
    /// <summary>Why it's as it is, for the review (from an env group, a reference resolved…).</summary>
    public string? Note { get; init; }
    /// <summary>The owner left it out on the review.</summary>
    public bool Include { get; set; } = true;
    /// <summary>
    /// A shared variable's (<see cref="MoveProject.Shared"/>): the services (their <see cref="MoveService.Key"/>) that use
    /// it, as an env group linked to some of them; empty: every service of the project.
    /// </summary>
    public List<string> UsedBy { get; init; } = [];
}

/// <summary>A domain as it comes over: added to the app, its DNS left where it is until the owner presses Point it here (the Domains card).</summary>
public sealed class MoveDomain
{
    public required string Hostname { get; init; }
    /// <summary>The service's main domain (the one the others redirect to, the uptime check's).</summary>
    public bool Main { get; init; }
    /// <summary>The domain this one redirects to on the host (www → apex): it becomes that domain's redirect twin.</summary>
    public string? RedirectTo { get; init; }
    public string? Note { get; init; }
    public bool Include { get; set; } = true;
}

/// <summary>A command the host runs on a schedule (cron, in UTC unless <see cref="TimeZone"/> says).</summary>
public sealed record MoveSchedule(string Name, string Cron, string Command, string? TimeZone = null);

/// <summary>A persistent folder of the service's: made empty here, its files listed to copy by hand.</summary>
public sealed record MoveVolume(string MountPath, int? SizeGb = null, string? Name = null);

public enum NoteKind
{
    /// <summary>Worth knowing; nothing to do.</summary>
    Info,
    /// <summary>Something the owner does: the text says the step.</summary>
    Step,
    /// <summary>Doesn't come over: the text says why.</summary>
    Cant,
}

public sealed record MoveNote(NoteKind Kind, string Text);

/// <summary>One service of a project: one Gitberth app (a Cron one, a scheduled command of the app with its code).</summary>
public sealed class MoveService
{
    /// <summary>The host's ID for it, unique in the project; what variables' <see cref="MoveVariable.PointsAt"/> and datastores' uses name.</summary>
    public required string Key { get; init; }
    /// <summary>The app's name here; the review can change it.</summary>
    public required string Name { get; set; }
    /// <summary>What it is; the review can make a web app private or a worker, or a worker a web app (a site and a scheduled job stay as they are).</summary>
    public ServiceRole Role { get; set; } = ServiceRole.Web;
    /// <summary>The code; the review can change the repo, branch and folder (and must give a repo when it <see cref="MoveCode.NeedsRepo"/>).</summary>
    public required MoveCode Code { get; set; }
    public BuildSettings Build { get; set; } = new();
    /// <summary>The port the host sent traffic to, when it said (Fly's internal_port); null: detection's, with PORT set. The review can change it.</summary>
    public int? Port { get; set; }
    /// <summary>The path its health check asks (/health); the review can change it.</summary>
    public string? HealthPath { get; set; }
    /// <summary>Run before each new version starts (Heroku's release phase, Render's and Railway's pre-deploy, Fly's release_command).</summary>
    public string? ReleaseCommand { get; set; }
    public bool AutoDeploy { get; init; } = true;
    /// <summary>Build filters: gitignore-style patterns, one per line, as the app's WatchPaths and IgnoredPaths.</summary>
    public string? WatchPaths { get; init; }
    public string? IgnoredPaths { get; init; }
    public int? MemoryMb { get; init; }
    public double? Cpus { get; init; }
    /// <summary>How many copies the host ran, and where: listed only (an app runs once here).</summary>
    public int? Instances { get; init; }
    public string? Region { get; init; }
    /// <summary>
    /// The names other services reached it by on the host's private network (api.railway.internal, Render's internal
    /// host, app.internal or app.flycast on Fly): in a variable that <see cref="MoveVariable.PointsAt"/> this service,
    /// each becomes its app's name on Gitberth's network.
    /// </summary>
    public List<string> PrivateHosts { get; init; } = [];
    public List<MoveVariable> Variables { get; init; } = [];
    /// <summary>
    /// The host's environments that last (Vercel's custom environments): each becomes an environment of the app here, with
    /// the branch it follows and its variables (<see cref="MoveVariable.Environment"/>).
    /// </summary>
    public List<MoveEnvironment> Environments { get; init; } = [];
    public List<MoveDomain> Domains { get; init; } = [];
    /// <summary>Its scheduled commands; the review can change each one, or take it out.</summary>
    public List<MoveSchedule> Schedules { get; init; } = [];
    public List<MoveVolume> Volumes { get; init; } = [];
    public List<MoveNote> Notes { get; init; } = [];
    /// <summary>The owner left it out on the review.</summary>
    public bool Include { get; set; } = true;
    /// <summary>
    /// The database driver its code uses that only reaches its own host's database (Neon's serverless driver…), as the review
    /// read it (<see cref="HostDrivers"/>); null for none, or code that wasn't read. The move asks the driver's stand-in
    /// (<see cref="IHostDriverStandIn"/>) about it once its database is made here.
    /// </summary>
    public HostDriver? Driver { get; set; }
    /// <summary>
    /// Its code has a Dockerfile of its own, which its build uses as it is (<see cref="AppCode.OwnDockerfile"/>): a stand-in's
    /// CA reaches the app once it runs, not that build.
    /// </summary>
    public bool OwnDockerfile { get; set; }
}

/// <summary>An environment that lasts on the host (a Vercel custom environment): its name here, and the branch (or glob) it follows.</summary>
public sealed record MoveEnvironment(string Name, string Branch);

/// <summary>A datastore's kind: Storage is a file store (Vercel Blob), which Gitberth's file storage can stand for, empty.</summary>
public enum DatastoreKind { Postgres, Redis, MySql, Mongo, Other, Storage }

/// <summary>What happens to a database on the move.</summary>
public enum DataChoice
{
    /// <summary>Copy it here: a Gitberth Postgres, with the data copied in.</summary>
    Copy,
    /// <summary>Start empty here: a Gitberth database of the same kind, empty.</summary>
    Empty,
    /// <summary>Leave it where it is: the variables keep pointing at it.</summary>
    Keep,
}

/// <summary>Which part of a datastore's address a variable holds: the whole URL, or one piece of it (Railway's PGHOST, PGPASSWORD…).</summary>
public enum DatastorePart { Url, Host, Port, User, Password, Database }

/// <summary>
/// Who uses a datastore: a service, under one of its variables, holding the whole URL (DATABASE_URL) or one part of it
/// (PGHOST). A datastore moved here gives each the same part of the new database's address.
/// </summary>
public sealed record DatastoreUse(string ServiceKey, string Variable, DatastorePart Part = DatastorePart.Url);

/// <summary>A database of the project's: Postgres, Redis, or a kind Gitberth doesn't make yet (kept where it is).</summary>
public sealed class MoveDatastore
{
    /// <summary>What <see cref="Server"/> holds for "A new Postgres server", made by the move before the database (never a container's name).</summary>
    public const string NewServer = "(new)";

    public required string Key { get; init; }
    public DatastoreKind Kind { get; init; }
    public required string Name { get; init; }
    /// <summary>Its version as the host says it ("17", "16.4"); the review may ask the database itself when the host doesn't say.</summary>
    public string? Version { get; set; }
    /// <summary>A connection string that reaches it from here, for the copy: memory only, like the token.</summary>
    public string? Url { get; set; }
    /// <summary>Why the data can't be copied from here (no outside address; a kind Gitberth doesn't make), or null.</summary>
    public string? Unreachable { get; init; }
    public List<DatastoreUse> UsedBy { get; init; } = [];
    /// <summary>
    /// What the host's reading suggests (Copy when its data can be copied from here, Empty when it can't, Keep when it has to
    /// stay): a hint the review shows with the choice, never picked by itself.
    /// </summary>
    public DataChoice Suggested { get; init; } = DataChoice.Copy;
    /// <summary>
    /// What the owner picked on the review; null until they pick, and Move in waits for it. A kind Gitberth doesn't make is
    /// always left where it is (<see cref="MoveInService.ChoiceOf"/>).
    /// </summary>
    public DataChoice? Pick { get; set; }
    /// <summary>
    /// Where a Postgres made here goes (Copy or Empty): a Postgres server's container, <see cref="NewServer"/> for a new one,
    /// or null for the server new databases go on (Settings › Databases). The review has the owner pick it.
    /// </summary>
    public string? Server { get; set; }
}

/// <summary>
/// A Postgres server a database can move to (the review's Where): its container, its version (180001), how many of
/// Gitberth's apps' databases it has, and every name and address it's reached by (its aliases on its networks).
/// </summary>
/// <param name="Kind">Postgres, or MySQL for a MySQL server (whose version is <paramref name="Text"/>).</param>
public sealed record MoveServer(string Container, int Version, int Databases, IReadOnlyList<string>? Names = null,
    Gitberth.Data.DatabaseKind Kind = Gitberth.Data.DatabaseKind.Postgres, string? Text = null)
{
    /// <summary>"18.1", or a MySQL's "8.4.7".</summary>
    public string VersionText => Text ?? Gitberth.Databases.PostgresSql.VersionText(Version);

    /// <summary>"postgres · Postgres 18.1, 3 databases".</summary>
    public string Label => $"{Container} · {Gitberth.Databases.DatabaseService.KindText(Kind)} {VersionText}, {MoveInService.Count(Databases, "database")}";

    /// <summary>
    /// The database is on this server now (a Postgres Gitberth can use, on its network, holds the old one: its address
    /// names this server): it isn't a place to move it to, and a copy into it is refused (it would be the server itself).
    /// </summary>
    public bool Holds(MoveDatastore d) =>
        ((Gitberth.Databases.DatabaseUrls.ParsePostgres(d.Url) ?? Gitberth.Databases.DatabaseUrls.ParseMySql(d.Url))?.Host ?? Gitberth.Databases.DatabaseUrls.ParseMongo(d.Url)?.Host) is { Length: > 0 } host
        && (string.Equals(host, Container, StringComparison.OrdinalIgnoreCase) || (Names ?? []).Contains(host, StringComparer.OrdinalIgnoreCase));
}

/// <summary>The move setting up "A new Postgres server" (<see cref="MoveDatastore.NewServer"/>): its container once it takes connections, or why it didn't come to be.</summary>
public sealed record ServerMade(string? Container, string? Problem = null);

/// <summary>One project, read whole: what becomes apps, databases and shared variables, and what's only listed.</summary>
public sealed class MoveProject
{
    public required HostKind Host { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public List<MoveService> Services { get; init; } = [];
    public List<MoveDatastore> Datastores { get; init; } = [];
    /// <summary>Variables several services use (Render's env groups, Railway's shared variables): Settings › Shared variables.</summary>
    public List<MoveVariable> Shared { get; init; } = [];
    public List<MoveNote> Notes { get; init; } = [];
}

/// <summary>Where an app came from, for its page's line ("Moved in from Vercel, project shop, on 16 December"): AppDefinition.MovedFrom as JSON.</summary>
public sealed record MovedFrom(HostKind Host, string Project, string? Service, DateTime At)
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    /// <summary>The column's JSON; null for none.</summary>
    public static string? ToJson(MovedFrom? from) => from is null ? null : System.Text.Json.JsonSerializer.Serialize(from, Json);

    /// <summary>The column's value; null for none, or JSON that can't be read (the page then says nothing).</summary>
    public static MovedFrom? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<MovedFrom>(json, Json) is { Project.Length: > 0 } from ? from : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>A host's name as people write it: Vercel, Fly.io; "a repository" for one read without a token.</summary>
    public static string HostName(HostKind host) => host switch
    {
        HostKind.Fly => "Fly.io",
        HostKind.Repo => "a repository",
        _ => host.ToString(),
    };

    /// <summary>What the host calls the thing an app came from: Vercel's and Railway's project, Netlify's site, Render's service.</summary>
    public static string UnitName(HostKind host) => host switch
    {
        HostKind.Netlify => "site",
        HostKind.Heroku or HostKind.Fly => "app",
        HostKind.Render => "service",
        HostKind.Repo => "repo",
        _ => "project",
    };

    /// <summary>
    /// The app page's line: "Moved in from Vercel (project shop) on 16 December", with the service when it's another name
    /// ("(project shop, service api)"), and the year when it isn't this one.
    /// </summary>
    public string Line(DateTime now)
    {
        var service = Service is { Length: > 0 } s && s != Project ? $", service {s}" : "";
        var local = At.Kind == DateTimeKind.Utc ? At.ToLocalTime() : At;
        var when = local.ToString(local.Year == now.Year ? "d MMMM" : "d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        return $"Moved in from {HostName(Host)} ({UnitName(Host)} {Project}{service}) on {when}";
    }
}
