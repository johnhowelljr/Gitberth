using System.Collections.Concurrent;
using System.Globalization;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Network;
using Gitberth.Services;
using Gitberth.Sources;

namespace Gitberth.Databases;

/// <summary>
/// A MySQL or MariaDB server Gitberth found: a container of a mysql or mariadb image. Gitberth makes apps' databases on one
/// it can use: it runs, it's on the shared network (apps reach it by <see cref="Alias"/>), and Gitberth signs in to it
/// inside its container as root (the client through docker exec), with the root password its settings give.
/// </summary>
/// <param name="Kind">MySQL or MariaDB: its image's, or what the server says it is once Gitberth signed in.</param>
/// <param name="Version">What it says its version is ("8.4.7", "11.4.9-MariaDB…"), once Gitberth signed in to it.</param>
/// <param name="Problem">Why Gitberth can't use it; null when it can.</param>
/// <param name="Names">Every name it's reached by (its own and its aliases on each network).</param>
/// <param name="Addresses">Its addresses on its networks: an import's source there would be the server itself.</param>
public sealed record MySqlServer(string Container, string Image, DatabaseKind Kind, string? Alias, bool Running, string? Version, string? Problem,
    IReadOnlyList<string> Names, IReadOnlyList<string>? Addresses = null)
{
    public bool Usable => Problem is null && Version is not null;

    /// <summary>"8.4.7", or the image's tag before Gitberth signed in.</summary>
    public string VersionText => Version is { } v ? MySqlSql.VersionText(v)
        : Image.Split('@')[0] is var tagged && tagged.LastIndexOf(':') is var colon and > 0 && colon > tagged.LastIndexOf('/') ? tagged[(colon + 1)..] : Image;

    /// <summary>"MySQL" or "MariaDB".</summary>
    public string KindText => MySqlSql.Word(Kind);
}

/// <summary>How Gitberth signs in to a MySQL or MariaDB server as root, for <see cref="MySqlAdmin"/>. The password only ever goes into the client's environment.</summary>
internal sealed record MySqlLogin(string Container, DatabaseKind Kind, string? Password, string Version, string Alias);

/// <summary>
/// The MySQL and MariaDB servers on this host (Settings › Databases), as <see cref="DatabaseServers"/> keeps the Postgres
/// ones: every container of a mysql or mariadb image, whether Gitberth can use it and why not, and the one each kind's new
/// databases go on (the one Settings chose, else the only one it can use). "Create a MySQL server" and "Create a MariaDB
/// server" make one as a normal app from <see cref="MySqlImage"/> or <see cref="MariaDbImage"/>, pinned by tag and digest
/// (AppCreator, like New app from an image): container mysql or mariadb (or the first free variant), a named volume at the
/// image's data path, a generated root password kept as a secret variable, the shared network with that name as its alias,
/// no published port, and updates that only tell (a database is never updated by itself).
/// </summary>
public sealed class MySqlServers(Engines.HomeEngine home, SettingsService settings, GitberthOptions options, ILogger<MySqlServers> logger,
    Lazy<ImageService>? images = null, Lazy<AppCreator>? creator = null, Audit.AuditLog? audit = null)
{
    private readonly IDockerCli _docker = home.Cli;

    /// <summary>The image a MySQL server Gitberth sets up runs: MySQL 8.4, its long-term release, pinned by tag and digest.</summary>
    public const string MySqlImage = "mysql:8.4@sha256:2eefa37102820b382a2655dd5f0d3c237dc9e7101881cf8606f0552b134676ac";

    /// <summary>The image a MariaDB server Gitberth sets up runs: MariaDB 11.4, its long-term release, pinned by tag and digest.</summary>
    public const string MariaDbImage = "mariadb:11.4@sha256:a106fece95d9c406df814614fb6c7922df0687a04b38810c794223e12758eca0";

    /// <summary>A kind's image.</summary>
    public static string ImageOf(DatabaseKind kind) => kind == DatabaseKind.MariaDb ? MariaDbImage : MySqlImage;

    /// <summary>A kind's image as it's said: mysql:8.4, mariadb:11.4.</summary>
    public static string ImageText(DatabaseKind kind) => ImageOf(kind).Split('@')[0];

    private static readonly TimeSpan ProbeFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FailedProbeFor = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, (DateTime At, string? Version, string? Problem, DatabaseKind? Says)> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<DatabaseKind, ServerCreation> _creations = new();

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <summary>How long one docker exec that asks a server something is waited for (shorter in tests).</summary>
    internal TimeSpan AskWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a server just set up is waited for to take connections (shorter in tests).</summary>
    internal TimeSpan ReadyWait { get; init; } = TimeSpan.FromMinutes(3);

    internal TimeSpan ReadyPoll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>A kind's server being set up now, or the last one since Gitberth started; null for none.</summary>
    public ServerCreation? Creation(DatabaseKind kind) => _creations.GetValueOrDefault(kind);

    /// <summary>The kind an image's container is: MariaDB for mariadb, MySQL for mysql and Percona's; null for any other image.</summary>
    public static DatabaseKind? KindOfImage(string image) => ContainerService.Repository(image).ToLowerInvariant() switch
    {
        "mariadb" => DatabaseKind.MariaDb,
        "mysql" or "percona-server" or "percona" => DatabaseKind.MySql,
        _ => null,
    };

    /// <summary>Every MySQL and MariaDB server on the host (of <paramref name="kind"/> alone when given), those Gitberth can use first, then by name.</summary>
    public async Task<IReadOnlyList<MySqlServer>> ListAsync(DatabaseKind? kind = null, CancellationToken ct = default)
    {
        var (all, error) = await _docker.ListContainersAsync(managedOnly: false, ct);
        if (error is not null) throw new InvalidOperationException($"Docker didn't list its containers ({error}).");
        var names = all.Where(c => KindOfImage(c.Image) is not null && !HostScanHelper.IsHelper(c.Labels, c.Name) && !c.Labels.ContainsKey(ContainerSpecFactory.BridgeLabel))
            .Select(c => c.Name).ToList();
        if (names.Count == 0) return [];
        var list = new List<MySqlServer>();
        foreach (var d in await _docker.InspectContainersAsync(names, ct))
        {
            var (server, _) = await ReadAsync(d, ct);
            if (kind is null || server.Kind == kind) list.Add(server);
        }
        return list.OrderBy(s => s.Usable ? 0 : 1).ThenBy(s => s.Container, StringComparer.Ordinal).ToList();
    }

    private static string DefaultKey(DatabaseKind kind) => kind == DatabaseKind.MariaDb ? SettingKeys.DatabasesDefaultMariaDb : SettingKeys.DatabasesDefaultMySql;

    /// <summary>The server a kind's new databases go on: the one Settings chose while Gitberth can use it, else the only one it can use.</summary>
    public async Task<MySqlServer?> DefaultAsync(DatabaseKind kind, IReadOnlyList<MySqlServer>? servers = null, CancellationToken ct = default)
    {
        servers ??= await ListAsync(kind, ct);
        var mine = servers.Where(s => s.Kind == kind).ToList();
        var chosen = await settings.GetAsync(DefaultKey(kind), ct);
        if (chosen is not null && mine.FirstOrDefault(s => s.Container == chosen && s.Usable) is { } saved) return saved;
        var usable = mine.Where(s => s.Usable).ToList();
        return usable.Count == 1 ? usable[0] : null;
    }

    /// <summary>Makes a server the default for its kind's new databases. Null when it's saved, else why not.</summary>
    public async Task<string?> SetDefaultAsync(string container, CancellationToken ct = default)
    {
        var servers = await ListAsync(null, ct);
        if (servers.FirstOrDefault(s => s.Container == container) is not { } server) return $"There's no MySQL or MariaDB server called {container}.";
        if (!server.Usable) return $"Gitberth can't use {container}: {server.Problem}";
        var key = DefaultKey(server.Kind);
        var before = await settings.GetAsync(key, ct);
        if (before == container) return null;
        await settings.SetAsync(key, container, ct);
        audit?.Record(new Audit.AuditEntry("settings.databases.changed", $"Made {container} the {server.KindText} server new {server.KindText} databases go on.")
        {
            Target = "Databases",
            Changes = [new($"Default {server.KindText} server", before ?? "none chosen", container)],
        });
        return null;
    }

    /// <summary>How Gitberth signs in to the server; null when there's no such server or Gitberth can't use it.</summary>
    internal async Task<(MySqlServer? Server, MySqlLogin? Login)> LoginAsync(string container, CancellationToken ct = default)
    {
        var details = (await _docker.InspectContainersAsync([container], ct)).FirstOrDefault();
        if (details is null || KindOfImage(details.Image) is null) return (null, null);
        return await ReadAsync(details, ct);
    }

    /// <summary>The root password a server's settings give it: MYSQL_ROOT_PASSWORD or MARIADB_ROOT_PASSWORD; "" when it may have none; null when it can't be known.</summary>
    internal static string? RootPassword(IReadOnlyList<KeyValuePair<string, string>> env, out string? why)
    {
        string? Env(params string[] keys) => keys.Select(k => env.LastOrDefault(e => e.Key == k).Value).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        why = null;
        if (Env("MYSQL_ROOT_PASSWORD", "MARIADB_ROOT_PASSWORD") is { } password) return password;
        if (Env("MYSQL_ALLOW_EMPTY_PASSWORD", "MARIADB_ALLOW_EMPTY_ROOT_PASSWORD") is { } yes && yes.ToLowerInvariant() is "yes" or "1" or "true") return "";
        why = Env("MYSQL_RANDOM_ROOT_PASSWORD", "MARIADB_RANDOM_ROOT_PASSWORD") is not null ? "its root password is a random one only its first log showed"
            : Env("MYSQL_ROOT_PASSWORD_FILE", "MARIADB_ROOT_PASSWORD_FILE") is not null ? "its root password is in a file of its own (…_ROOT_PASSWORD_FILE)"
            : "its settings don't give its root password (MYSQL_ROOT_PASSWORD or MARIADB_ROOT_PASSWORD)";
        return null;
    }

    // The server as it is now, and how to sign in to it when Gitberth can: its sign-in checked at most every ProbeFor.
    private async Task<(MySqlServer Server, MySqlLogin? Login)> ReadAsync(ContainerDetails d, CancellationToken ct)
    {
        var kind = KindOfImage(d.Image) ?? DatabaseKind.MySql;
        var password = RootPassword(d.Env, out var noPassword);
        var names = ContainerService.HostNamesOf(d);
        var shared = d.Networks.FirstOrDefault(n => n.Name == options.Network);
        var alias = shared is null ? null
            : shared.Aliases.FirstOrDefault(a => a.Length > 0 && a != d.Name && !(a.Length == 12 && a.All(char.IsAsciiHexDigitLower))) ?? d.Name;
        string? problem = !d.Running ? "It isn't running."
            : shared is null ? $"It isn't on Gitberth's network ({options.Network}), so apps can't reach it by name."
            : null;
        string? version = null;
        if (problem is null)
        {
            var key = d.Id + "|" + (password ?? "");
            if (!_probes.TryGetValue(key, out var probe) || Now() - probe.At > (probe.Problem is null ? ProbeFor : FailedProbeFor))
            {
                probe = await ProbeAsync(d.Name, kind, password, noPassword, ct);
                _probes[key] = probe;
            }
            (version, problem) = (probe.Version, probe.Problem);
            if (probe.Says is { } says) kind = says;
        }
        var addresses = d.Networks.Select(n => n.IpAddress).OfType<string>().Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var server = new MySqlServer(d.Name, d.Image, kind, alias, d.Running, version, problem, names, addresses);
        return (server, server.Usable ? new MySqlLogin(d.Name, kind, password, version!, alias!) : null);
    }

    private async Task<(DateTime At, string? Version, string? Problem, DatabaseKind? Says)> ProbeAsync(string container, DatabaseKind kind, string? password, string? noPassword,
        CancellationToken ct)
    {
        ProcessResult r;
        using (var ask = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            ask.CancelAfter(AskWait);
            try
            {
                r = await _docker.ExecAsync(container, MySqlSql.AsRoot(kind), MySqlSql.Probe, MySqlAdmin.Env(password), ask.Token, maxCapture: 16 * 1024);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (Now(), null, $"Gitberth couldn't sign in to it as root (it didn't answer within {AskWait.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds).", null);
            }
        }
        if (!r.Ok)
            return (Now(), null, $"Gitberth couldn't sign in to it as root ({MySqlAdmin.FirstLine(r.ErrorText) ?? $"{MySqlSql.Client(kind)} failed"}){(noPassword is null ? "" : $": {noPassword}")}.", null);
        if (MySqlSql.ParseProbe(r.StdOut) is not { } answer) return (Now(), null, "Gitberth couldn't read its version as root.", null);
        DatabaseKind? says = answer.Version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? DatabaseKind.MariaDb : DatabaseKind.MySql;
        return answer.Admin
            ? (Now(), answer.Version, null, says)
            : (Now(), answer.Version, "root can't make users and grant rights there, so Gitberth can't make apps' databases on it.", says);
    }

    /// <summary>Forgets what Gitberth knows of the servers' sign-ins, so the next look checks them again.</summary>
    public void Forget() => _probes.Clear();

    /// <summary>
    /// Sets up a kind's server as a normal app, in the background; one under way is returned as it is. Once it's made, it
    /// becomes its kind's default when none was chosen.
    /// </summary>
    public ServerCreation Create(DatabaseKind kind)
    {
        if (!MySqlSql.IsMySql(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (_creations.TryGetValue(kind, out var running) && !running.Completion.IsCompleted) return running;
        if (creator is null || images is null) throw new InvalidOperationException("Gitberth can't set up a server from here.");
        var creation = new ServerCreation();
        var word = MySqlSql.Word(kind);
        creation.Completion = Task.Run(async () =>
        {
            CreateResult result;
            try
            {
                result = await CreateCoreAsync(kind, creation);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Setting up a {Kind} server failed", word);
                result = new CreateResult(false, $"The {word} server couldn't be set up: {ex.Message}", null, null, null);
            }
            creation.Enter(result.Ok ? "Done" : "Failed");
            audit?.Record(new Audit.AuditEntry("settings.databases.server.created", result.Ok
                ? $"Set up the {word} server {result.Key} ({ImageText(kind)}) for apps' databases."
                : $"Couldn't set up a {word} server: {Audit.AuditLog.Clean(result.Message, 300)?.TrimEnd('.')}.")
            {
                Outcome = result.Ok ? Audit.AuditOutcome.Succeeded : Audit.AuditOutcome.Failed,
                AppId = result.AppId, AppName = result.Ok ? word : null, Container = result.Key, Target = "Databases",
                Changes = [new("Image", null, ImageText(kind))],
            });
            return result;
        });
        _creations[kind] = creation;
        return creation;
    }

    private async Task<CreateResult> CreateCoreAsync(DatabaseKind kind, ServerCreation creation)
    {
        var image = ImageOf(kind);
        var pull = images!.Value.StartPull(image);
        var pulled = await pull.Completion;
        if (!pulled.Ok) return new CreateResult(false, pulled.Message, null, null, null);
        creation.Enter("Creating");
        var draft = await creator!.Value.DraftFromImageAsync(image, AppSource.Registry, null, CancellationToken.None);
        draft = ServerDraft(draft, kind);
        var plan = await creator.Value.PlanAsync(draft, CancellationToken.None);
        if (!plan.CanCreate) return new CreateResult(false, plan.Problems.FirstOrDefault()?.Message ?? plan.Disk.Problem ?? "It can't be created as it is.", null, null, null);
        var job = creator.Value.Start(plan);
        job.Changed += () => creation.Enter(job.Phase == "Done" ? "Initializing" : job.Phase);
        var result = await job.Completion;
        if (result.Ok)
        {
            creation.Enter("Initializing");
            await ReadyAsync(plan.Container, kind);
            if (await settings.GetAsync(DefaultKey(kind)) is null) await settings.SetAsync(DefaultKey(kind), plan.Container);
            result = result with { Key = plan.Container };
        }
        return result;
    }

    /// <summary>
    /// A server's draft from the image's (its generated root password, marked secret; a named volume at its data path):
    /// called MySQL or MariaDB, its container named like its slug, every port inside only, updates that only tell.
    /// </summary>
    internal static NewAppDraft ServerDraft(NewAppDraft draft, DatabaseKind kind) => draft with
    {
        Name = MySqlSql.Word(kind),
        ContainerIsSlug = true,
        Settings = draft.Settings with
        {
            Ports = draft.Settings.Ports.Select(p => p with { Access = PortAccess.Internal, HostPort = null, HostIp = null }).ToList(),
        },
        Options = draft.Options with { Name = MySqlSql.Word(kind), WebPort = null, Updates = UpdatePolicy.Notify, Pinned = true },
    };

    /// <summary>
    /// A server just made sets itself up on its first start (its data folder, then a server of its own on its socket alone,
    /// stopped again) before it takes connections over TCP, as apps reach it: asked every <see cref="ReadyPoll"/>, for
    /// <see cref="ReadyWait"/> at most, and not at all once it stopped. Then what Gitberth knew of its sign-in goes.
    /// </summary>
    internal async Task ReadyAsync(string container, DatabaseKind kind)
    {
        var until = Now() + ReadyWait;
        string? password = null;
        try
        {
            password = RootPassword((await _docker.InspectContainersAsync([container])).FirstOrDefault()?.Env ?? [], out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Couldn't read {Container}'s settings", container);
        }
        while (true)
        {
            using var ask = new CancellationTokenSource(AskWait);
            try
            {
                if ((await _docker.ExecAsync(container, MySqlSql.Ping(kind), null, MySqlAdmin.Env(password), ask.Token)).Ok) break;
                if (await _docker.InspectStateAsync(container, ask.Token) is { Running: false })
                {
                    logger.LogWarning("{Container} stopped while it set itself up: see its logs", container);
                    break;
                }
            }
            catch (OperationCanceledException) when (ask.IsCancellationRequested)
            {
                logger.LogDebug("Docker didn't answer within {Wait} whether {Container} takes connections yet", AskWait, container);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Couldn't ask {Container} whether it takes connections yet", container);
            }
            if (Now() >= until) break;
            await Task.Delay(ReadyPoll);
        }
        Forget();
    }
}
