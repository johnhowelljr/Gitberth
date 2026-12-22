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
/// A MongoDB server Gitberth found: a container of a mongo image. Gitberth makes apps' databases on one it can use: it runs,
/// it's on the shared network (apps reach it by <see cref="Alias"/>), its settings give its admin's name and password
/// (MONGO_INITDB_ROOT_USERNAME and MONGO_INITDB_ROOT_PASSWORD), and that admin may make users.
/// </summary>
/// <param name="Version">What it says its version is ("8.0.4"), once Gitberth signed in to it.</param>
/// <param name="Problem">Why Gitberth can't use it; null when it can.</param>
/// <param name="Names">Every name it's reached by (its own and its aliases on each network).</param>
/// <param name="Addresses">Its addresses on its networks: an import's source there would be the server itself.</param>
/// <param name="Admin">The admin Gitberth signs in as (its name, never its password).</param>
public sealed record MongoServer(string Container, string Image, string? Alias, bool Running, string? Version, string? Problem, IReadOnlyList<string> Names,
    IReadOnlyList<string>? Addresses = null, string? Admin = null)
{
    public bool Usable => Problem is null && Version is not null;

    /// <summary>"8.0.4", or the image's tag before Gitberth signed in.</summary>
    public string VersionText => Version is { } v ? MongoScripts.VersionText(v)
        : Image.Split('@')[0] is var tagged && tagged.LastIndexOf(':') is var colon and > 0 && colon > tagged.LastIndexOf('/') ? tagged[(colon + 1)..] : Image;
}

/// <summary>How Gitberth signs in to a MongoDB server as its admin, for <see cref="MongoAdmin"/>. The password only ever goes into the exec's environment.</summary>
public sealed record MongoLogin(string Container, string User, string Password, string AuthDatabase, string Version, string Alias);

/// <summary>
/// The MongoDB servers on this host (Settings › Databases), as <see cref="MySqlServers"/> keeps the MySQL ones: every
/// container of a mongo image, whether Gitberth can use it and why not, and the one new MongoDB databases go on (the one
/// Settings chose, else the only one it can use). "Create a MongoDB server" makes one as a normal app from
/// <see cref="Image"/>, pinned by tag and digest: container mongodb (or the first free variant), a named volume at its data
/// path, authentication on with an admin user (root) whose generated password is kept as a secret variable, the shared
/// network with that name as its alias, no published port, and updates that only tell.
/// </summary>
public sealed class MongoServers(Engines.HomeEngine home, SettingsService settings, GitberthOptions options, ILogger<MongoServers> logger,
    Lazy<ImageService>? images = null, Lazy<AppCreator>? creator = null, Audit.AuditLog? audit = null)
{
    private readonly IDockerCli _docker = home.Cli;

    /// <summary>
    /// The image a MongoDB server Gitberth sets up runs: MongoDB 8.0, its supported major line, pinned by tag and digest.
    /// MongoDB is under the SSPL: its own image runs unmodified, as a container of its own.
    /// </summary>
    public const string Image = "mongo:8.0@sha256:409c6c0c62512e19f2b24460e17d5114ed147d555ef4b782d72c902cb816c81c";

    /// <summary>The image as it's said: mongo:8.0.</summary>
    public static string ImageText => Image.Split('@')[0];

    /// <summary>The admin a server Gitberth sets up has (in its admin database): Gitberth's, never an app's.</summary>
    public const string AdminUser = "root";

    /// <summary>What the app of a server Gitberth sets up is called: its container (and the name apps reach it by) is mongodb.</summary>
    public const string AppName = "MongoDB";

    private static readonly TimeSpan ProbeFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FailedProbeFor = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, (DateTime At, string? Version, string? Problem)> _probes = new(StringComparer.Ordinal);
    private ServerCreation? _creation;

    /// <summary>Stands in for the clock in tests.</summary>
    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <summary>How long one docker exec that asks a server something is waited for (shorter in tests).</summary>
    internal TimeSpan AskWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a server just set up is waited for to take connections (shorter in tests).</summary>
    internal TimeSpan ReadyWait { get; init; } = TimeSpan.FromMinutes(3);

    internal TimeSpan ReadyPoll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The server being set up now, or the last one since Gitberth started; null for none.</summary>
    public ServerCreation? Creation => Volatile.Read(ref _creation);

    /// <summary>Whether a container's image is MongoDB's: mongo, mongodb-community-server or bitnami/mongodb.</summary>
    public static bool IsMongoImage(string image) => ContainerService.Repository(image).ToLowerInvariant() is "mongo" or "mongodb-community-server" or "mongodb";

    /// <summary>Every MongoDB server on the host, those Gitberth can use first, then by name.</summary>
    public async Task<IReadOnlyList<MongoServer>> ListAsync(CancellationToken ct = default)
    {
        var (all, error) = await _docker.ListContainersAsync(managedOnly: false, ct);
        if (error is not null) throw new InvalidOperationException($"Docker didn't list its containers ({error}).");
        var names = all.Where(c => IsMongoImage(c.Image) && !HostScanHelper.IsHelper(c.Labels, c.Name) && !c.Labels.ContainsKey(ContainerSpecFactory.BridgeLabel))
            .Select(c => c.Name).ToList();
        if (names.Count == 0) return [];
        var list = new List<MongoServer>();
        foreach (var d in await _docker.InspectContainersAsync(names, ct))
            list.Add((await ReadAsync(d, ct)).Server);
        return list.OrderBy(s => s.Usable ? 0 : 1).ThenBy(s => s.Container, StringComparer.Ordinal).ToList();
    }

    /// <summary>The server new MongoDB databases go on: the one Settings chose while Gitberth can use it, else the only one it can use.</summary>
    public async Task<MongoServer?> DefaultAsync(IReadOnlyList<MongoServer>? servers = null, CancellationToken ct = default)
    {
        servers ??= await ListAsync(ct);
        var chosen = await settings.GetAsync(SettingKeys.DatabasesDefaultMongo, ct);
        if (chosen is not null && servers.FirstOrDefault(s => s.Container == chosen && s.Usable) is { } saved) return saved;
        var usable = servers.Where(s => s.Usable).ToList();
        return usable.Count == 1 ? usable[0] : null;
    }

    /// <summary>Makes a server the default for new MongoDB databases. Null when it's saved, else why not.</summary>
    public async Task<string?> SetDefaultAsync(string container, CancellationToken ct = default)
    {
        var servers = await ListAsync(ct);
        if (servers.FirstOrDefault(s => s.Container == container) is not { } server) return $"There's no MongoDB server called {container}.";
        if (!server.Usable) return $"Gitberth can't use {container}: {server.Problem}";
        var before = await settings.GetAsync(SettingKeys.DatabasesDefaultMongo, ct);
        if (before == container) return null;
        await settings.SetAsync(SettingKeys.DatabasesDefaultMongo, container, ct);
        audit?.Record(new Audit.AuditEntry("settings.databases.changed", $"Made {container} the MongoDB server new MongoDB databases go on.")
        {
            Target = "Databases",
            Changes = [new("Default MongoDB server", before ?? "none chosen", container)],
        });
        return null;
    }

    /// <summary>How Gitberth signs in to the server; null when there's no such server or Gitberth can't use it.</summary>
    public async Task<(MongoServer? Server, MongoLogin? Login)> LoginAsync(string container, CancellationToken ct = default)
    {
        var details = (await _docker.InspectContainersAsync([container], ct)).FirstOrDefault();
        if (details is null || !IsMongoImage(details.Image)) return (null, null);
        return await ReadAsync(details, ct);
    }

    /// <summary>
    /// The admin a server's settings give it: MONGO_INITDB_ROOT_USERNAME and MONGO_INITDB_ROOT_PASSWORD (the official image's,
    /// MongoDB's own image's MONGODB_INITDB_…), or Bitnami's MONGODB_ROOT_USER (root) and MONGODB_ROOT_PASSWORD; null when they
    /// can't be known, with why.
    /// </summary>
    public static (string User, string Password)? AdminOf(IReadOnlyList<KeyValuePair<string, string>> env, out string? why)
    {
        string? Env(params string[] keys) => keys.Select(k => env.LastOrDefault(e => e.Key == k).Value).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        why = null;
        var user = Env("MONGO_INITDB_ROOT_USERNAME", "MONGODB_INITDB_ROOT_USERNAME");
        var password = Env("MONGO_INITDB_ROOT_PASSWORD", "MONGODB_INITDB_ROOT_PASSWORD");
        if (user is not null && password is not null) return (user, password);
        if (Env("MONGODB_ROOT_PASSWORD") is { } bitnami) return (Env("MONGODB_ROOT_USER") ?? "root", bitnami);
        why = Env("MONGO_INITDB_ROOT_PASSWORD_FILE", "MONGO_INITDB_ROOT_USERNAME_FILE") is not null
            ? "its admin's password is in a file of its own (MONGO_INITDB_ROOT_PASSWORD_FILE)"
            : user is null && password is null
                ? "it has no admin user: authentication is off (its settings don't give MONGO_INITDB_ROOT_USERNAME and MONGO_INITDB_ROOT_PASSWORD), and Gitberth only puts apps' databases on a server that signs everyone in"
                : "its settings give only half its admin (MONGO_INITDB_ROOT_USERNAME and MONGO_INITDB_ROOT_PASSWORD go together)";
        return null;
    }

    // The server as it is now, and how to sign in to it when Gitberth can: its sign-in checked at most every ProbeFor.
    private async Task<(MongoServer Server, MongoLogin? Login)> ReadAsync(ContainerDetails d, CancellationToken ct)
    {
        var admin = AdminOf(d.Env, out var noAdmin);
        var names = ContainerService.HostNamesOf(d);
        var shared = d.Networks.FirstOrDefault(n => n.Name == options.Network);
        var alias = shared is null ? null
            : shared.Aliases.FirstOrDefault(a => a.Length > 0 && a != d.Name && !(a.Length == 12 && a.All(char.IsAsciiHexDigitLower))) ?? d.Name;
        string? problem = !d.Running ? "It isn't running."
            : shared is null ? $"It isn't on Gitberth's network ({options.Network}), so apps can't reach it by name."
            : admin is null ? $"Gitberth can't sign in to it: {noAdmin}."
            : null;
        string? version = null;
        if (problem is null)
        {
            var key = d.Id + "|" + admin!.Value.User + "|" + admin.Value.Password;
            if (!_probes.TryGetValue(key, out var probe) || Now() - probe.At > (probe.Problem is null ? ProbeFor : FailedProbeFor))
            {
                probe = await ProbeAsync(d.Name, admin.Value, ct);
                _probes[key] = probe;
            }
            (version, problem) = (probe.Version, probe.Problem);
        }
        var addresses = d.Networks.Select(n => n.IpAddress).OfType<string>().Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var server = new MongoServer(d.Name, d.Image, alias, d.Running, version, problem, names, addresses, admin?.User);
        return (server, server.Usable ? new MongoLogin(d.Name, admin!.Value.User, admin.Value.Password, "admin", version!, alias!) : null);
    }

    private async Task<(DateTime At, string? Version, string? Problem)> ProbeAsync(string container, (string User, string Password) admin, CancellationToken ct)
    {
        ProcessResult r;
        var login = new MongoLogin(container, admin.User, admin.Password, "admin", "", container);
        using (var ask = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            ask.CancelAfter(AskWait);
            try
            {
                r = await _docker.ExecAsync(container, MongoScripts.Shell(MongoScripts.Probe()), null, MongoScripts.AdminEnv(login), ask.Token, maxCapture: 16 * 1024);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (Now(), null, $"Gitberth couldn't sign in to it as {admin.User} (it didn't answer within {AskWait.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds).");
            }
        }
        if (MongoScripts.ParseProbe(r.StdOut) is not { } answer)
            return (Now(), null, $"Gitberth couldn't sign in to it as {admin.User} ({MongoScripts.Scrub(MongoScripts.Error(r.StdOut, r.ErrorText) ?? "mongosh failed", admin.Password)}).");
        return answer.Admin
            ? (Now(), answer.Version, null)
            : (Now(), answer.Version, $"{admin.User} can't make users there (it needs root or userAdminAnyDatabase), so Gitberth can't make apps' databases on it.");
    }

    /// <summary>Forgets what Gitberth knows of the servers' sign-ins, so the next look checks them again.</summary>
    public void Forget() => _probes.Clear();

    /// <summary>
    /// Sets up a MongoDB server as a normal app, in the background; one under way is returned as it is. Once it's made, it
    /// becomes the default when none was chosen.
    /// </summary>
    public ServerCreation Create()
    {
        if (Creation is { Completion.IsCompleted: false } running) return running;
        if (creator is null || images is null) throw new InvalidOperationException("Gitberth can't set up a server from here.");
        var creation = new ServerCreation();
        creation.Completion = Task.Run(async () =>
        {
            CreateResult result;
            try
            {
                result = await CreateCoreAsync(creation);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Setting up a MongoDB server failed");
                result = new CreateResult(false, $"The MongoDB server couldn't be set up: {ex.Message}", null, null, null);
            }
            creation.Enter(result.Ok ? "Done" : "Failed");
            audit?.Record(new Audit.AuditEntry("settings.databases.server.created", result.Ok
                ? $"Set up the MongoDB server {result.Key} ({ImageText}) for apps' databases."
                : $"Couldn't set up a MongoDB server: {Audit.AuditLog.Clean(result.Message, 300)?.TrimEnd('.')}.")
            {
                Outcome = result.Ok ? Audit.AuditOutcome.Succeeded : Audit.AuditOutcome.Failed,
                AppId = result.AppId, AppName = result.Ok ? "MongoDB" : null, Container = result.Key, Target = "Databases",
                Changes = [new("Image", null, ImageText)],
            });
            return result;
        });
        Volatile.Write(ref _creation, creation);
        return creation;
    }

    private async Task<CreateResult> CreateCoreAsync(ServerCreation creation)
    {
        var pull = images!.Value.StartPull(Image);
        var pulled = await pull.Completion;
        if (!pulled.Ok) return new CreateResult(false, pulled.Message, null, null, null);
        creation.Enter("Creating");
        var draft = await creator!.Value.DraftFromImageAsync(Image, AppSource.Registry, null, CancellationToken.None);
        draft = ServerDraft(draft, ImageHints.Password() + ImageHints.Password());
        var plan = await creator.Value.PlanAsync(draft, CancellationToken.None);
        if (!plan.CanCreate) return new CreateResult(false, plan.Problems.FirstOrDefault()?.Message ?? plan.Disk.Problem ?? "It can't be created as it is.", null, null, null);
        var job = creator.Value.Start(plan);
        job.Changed += () => creation.Enter(job.Phase == "Done" ? "Initializing" : job.Phase);
        var result = await job.Completion;
        if (result.Ok)
        {
            creation.Enter("Initializing");
            await ReadyAsync(plan.Container);
            if (await settings.GetAsync(SettingKeys.DatabasesDefaultMongo) is null) await settings.SetAsync(SettingKeys.DatabasesDefaultMongo, plan.Container);
            result = result with { Key = plan.Container };
        }
        return result;
    }

    /// <summary>
    /// A server's draft from the image's (a named volume at its data path): called MongoDB, its container named mongodb,
    /// authentication on with Gitberth's admin (root, a generated password marked secret), every port inside only, updates
    /// that only tell.
    /// </summary>
    internal static NewAppDraft ServerDraft(NewAppDraft draft, string password) => draft with
    {
        Name = AppName,
        ContainerIsSlug = true,
        Settings = draft.Settings with
        {
            Ports = draft.Settings.Ports.Select(p => p with { Access = PortAccess.Internal, HostPort = null, HostIp = null }).ToList(),
            Env =
            [
                .. draft.Settings.Env.Where(e => e.Key is not ("MONGO_INITDB_ROOT_USERNAME" or "MONGO_INITDB_ROOT_PASSWORD")),
                new EnvSetting("MONGO_INITDB_ROOT_USERNAME", AdminUser),
                new EnvSetting("MONGO_INITDB_ROOT_PASSWORD", password, Secret: true),
            ],
        },
        Options = draft.Options with { Name = AppName, WebPort = null, Updates = UpdatePolicy.Notify, Pinned = true },
    };

    /// <summary>
    /// A server just made sets itself up on its first start (a passing server on 127.0.0.1 alone makes its admin, then stops)
    /// before it takes connections at its own address, as apps reach it: asked there every <see cref="ReadyPoll"/>, for
    /// <see cref="ReadyWait"/> at most, and not at all once it stopped. Then what Gitberth knew of its sign-in goes.
    /// </summary>
    internal async Task ReadyAsync(string container)
    {
        var until = Now() + ReadyWait;
        (string User, string Password)? admin = null;
        try
        {
            admin = AdminOf((await _docker.InspectContainersAsync([container])).FirstOrDefault()?.Env ?? [], out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Couldn't read {Container}'s settings", container);
        }
        var login = new MongoLogin(container, admin?.User ?? AdminUser, admin?.Password ?? "", "admin", "", container);
        while (true)
        {
            using var ask = new CancellationTokenSource(AskWait);
            try
            {
                var r = await _docker.ExecAsync(container, MongoScripts.Ready, null, MongoScripts.AdminEnv(login), ask.Token, maxCapture: 16 * 1024);
                if (MongoScripts.ParseProbe(r.StdOut) is not null) break;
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
