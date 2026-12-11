using System.Globalization;

namespace Gitberth.Engines;

/// <summary>
/// An app as an engine's deploys face (<see cref="IEngineDeploys"/>) knows it: its ID and slug, and this Gitberth's install
/// ID. Every container made for the app carries all three in its labels, and the face changes no container that doesn't.
/// </summary>
public sealed record ServerAppRef(int AppId, string Slug, string InstallId);

/// <summary>One of a container's volumes: its key in the container (mp0), the volume itself, and where it's mounted.</summary>
/// <param name="Volume">The engine's name for the volume (local-lvm:vm-9001-disk-1): it moves with the volume from one container to another.</param>
public sealed record ServerVolume(string Key, string Volume, string Path, bool ReadOnly);

/// <summary>One of an app's containers on a server, as its configuration and its labels say.</summary>
/// <param name="Vmid">Its number on the server.</param>
/// <param name="Name">Its host name, which says what it is to the app (<see cref="ServerNames"/>).</param>
/// <param name="Running">Whether it runs now, as the server says it there and then.</param>
/// <param name="Mac">Its network card's address.</param>
/// <param name="RootVolume">Its own disk (its root file system): it goes with the container.</param>
public sealed record ServerContainer(int Vmid, string Name, bool Running, string Mac, IReadOnlyList<ServerVolume> Volumes, IReadOnlyDictionary<string, string> Labels,
    string? RootVolume = null)
{
    /// <summary>The deploy that made it; null when its labels don't say.</summary>
    public int? Deployment =>
        Labels.TryGetValue(ServerNames.DeploymentLabel, out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>The template it was made from (local:vztmpl/gitberth-shop-….tar); null when its labels don't say.</summary>
    public string? Template => Labels.GetValueOrDefault(ServerNames.TemplateLabel);
}

/// <summary>A volume a container gets new (an app's first deploy to a server, or one the app got since): where it's mounted, and its size.</summary>
public sealed record NewVolume(string Path, bool ReadOnly, int SizeGiB);

/// <summary>What a new container of an app is made with.</summary>
/// <param name="Name">Its host name (<see cref="ServerNames.Next"/> for a deploy's new container).</param>
/// <param name="Template">The template it's made from, as <see cref="IEngineDeploys.ShipAsync"/> gave it.</param>
/// <param name="Mac">The app's network card address (<see cref="ServerNames.DrawMac"/>).</param>
/// <param name="Env">Its environment, NAME=value each: the image's, then the app's, then the agent's key.</param>
/// <param name="Labels">Its labels: the app's three, its deploy and its template, and whatever else Gitberth keeps of it.</param>
/// <param name="Ports">The ports its app listens on, as (8080, "tcp"): they're reached at the container's own address.</param>
/// <param name="Image">The image it runs, as Gitberth names it on its own engine (gitberth/shop:1a2b3c4).</param>
/// <param name="RootGiB">The size of its own disk, in GiB.</param>
/// <param name="MemoryMib">Its memory; null for all of the node's.</param>
/// <param name="Cpus">The CPUs it may use (1.5); null for all of the node's.</param>
/// <param name="NewVolumes">Volumes it gets new (the app's first deploy there); a later deploy moves the old container's instead, and adds the app's new ones once they're moved (<see cref="IEngineDeploys.AddVolumesAsync"/>).</param>
/// <param name="Tags">Its tags besides gitberth.</param>
/// <param name="About">A sentence for its notes, above Gitberth's block: what it is, for whoever looks at it on the server.</param>
public sealed record ServerContainerSpec(string Name, string Template, string Mac, IReadOnlyList<string> Env, IReadOnlyDictionary<string, string> Labels,
    IReadOnlyList<(int Port, string Protocol)> Ports, string Image, int RootGiB, int? MemoryMib, double? Cpus, IReadOnlyList<NewVolume> NewVolumes,
    IReadOnlyList<string> Tags, string About);

/// <summary>
/// What a deploy asks of an engine that runs each app in a machine of its own, at an address of its own on the LAN (a
/// Proxmox server): the image shipped there as a template, the app's containers made from it, started, stopped, renamed
/// and destroyed, and its volumes moved from one container to the next. An engine like Docker, whose deploys replace
/// containers through its own faces, has none (<see cref="IEngine.Deploys"/> is null). It changes only containers whose
/// labels carry the app's install and app IDs (<see cref="ServerNames"/>), inside the numbers Gitberth may use there, and
/// only the app's own templates: never anything else, whatever its name.
/// </summary>
public interface IEngineDeploys
{
    /// <summary>The server's name, as the screens show it.</summary>
    string Name { get; }

    /// <summary>
    /// Why a variable can't go to a container there as it is, in words that never repeat its value; null when it can. The
    /// value is checked as the engine keeps it: what it would change or drop is refused.
    /// </summary>
    string? EnvProblem(string name, string value);

    /// <summary>
    /// Why Gitberth's apps can't be made there, in a sentence a screen shows (a Proxmox VE too old to make a container from
    /// an image); null when they can, and when it can't be asked now (what's made there asks again). Asked once, and kept.
    /// </summary>
    Task<string?> WhyNotAppsAsync(CancellationToken ct = default);

    /// <summary>
    /// An image archive (docker save's) shipped as the template <paramref name="fileName"/> (one of the app's own names,
    /// <see cref="ServerNames.TemplateFile"/>), streamed: nothing is sent when it's there already. The template's name on
    /// the server.
    /// </summary>
    Task<string> ShipAsync(ServerAppRef app, string archive, string fileName, CancellationToken ct = default);

    /// <summary>The app's templates there: its own names only.</summary>
    Task<IReadOnlyList<string>> TemplatesAsync(ServerAppRef app, CancellationToken ct = default);

    /// <summary>Deletes one of the app's templates; a name that isn't one of the app's own is refused.</summary>
    Task DeleteTemplateAsync(ServerAppRef app, string template, CancellationToken ct = default);

    /// <summary>The app's containers there, read now: only those whose labels carry its install and app IDs.</summary>
    Task<IReadOnlyList<ServerContainer>> ContainersAsync(ServerAppRef app, CancellationToken ct = default);

    /// <summary>
    /// A new container of the app, made from its template and set up as <paramref name="spec"/> says, stopped. Refused when a
    /// container that isn't one of the app's has the app's network card address (two cards of one address can't share the
    /// LAN, and the other would come up beside it).
    /// </summary>
    Task<ServerContainer> CreateAsync(ServerAppRef app, ServerContainerSpec spec, CancellationToken ct = default);

    /// <summary>
    /// Starts one of the app's containers, and waits until it has. Refused while another container with its network card
    /// address runs.
    /// </summary>
    Task StartAsync(ServerAppRef app, int vmid, CancellationToken ct = default);

    /// <summary>
    /// Stops one of the app's containers: a clean shutdown (its agent passes the app its stop signal), stopped at once once
    /// <paramref name="timeoutSeconds"/> are over; 0 stops it at once. One that isn't running counts as stopped.
    /// </summary>
    Task StopAsync(ServerAppRef app, int vmid, int timeoutSeconds, CancellationToken ct = default);

    /// <summary>Moves a volume (<paramref name="key"/>, mp0) from one of the app's containers to another; both are stopped.</summary>
    Task MoveVolumeAsync(ServerAppRef app, int from, string key, int to, CancellationToken ct = default);

    /// <summary>
    /// New volumes for one of the app's containers, which is stopped: each mounted at its path, at a mount point it doesn't
    /// use yet (a volume the app got after its first deploy there). The container as it is then.
    /// </summary>
    Task<ServerContainer> AddVolumesAsync(ServerAppRef app, int vmid, IReadOnlyList<NewVolume> volumes, CancellationToken ct = default);

    /// <summary>Gives one of the app's containers another host name, and says whether it starts when the server boots.</summary>
    Task RenameAsync(ServerAppRef app, int vmid, string name, bool startsAtBoot, CancellationToken ct = default);

    /// <summary>
    /// Destroys one of the app's containers with its own disk. One that still holds volumes is refused unless
    /// <paramref name="withVolumes"/> says they go too (the app's removal).
    /// </summary>
    Task DestroyAsync(ServerAppRef app, int vmid, bool withVolumes, CancellationToken ct = default);

    /// <summary>One of the app's containers' address on the LAN (its first card's IPv4), while it runs; null when it has none yet.</summary>
    Task<string?> AddressAsync(ServerAppRef app, int vmid, CancellationToken ct = default);

    /// <summary>Whether one of the app's containers runs now.</summary>
    Task<bool> RunningAsync(ServerAppRef app, int vmid, CancellationToken ct = default);
}

/// <summary>
/// The names and labels an app's containers and templates on a server go by, shared by the engines and the deploys. The
/// host name says what a container is to its app:
/// <list type="bullet">
/// <item>gb-&lt;slug&gt;: the one that runs (the app's container, as on this host);</item>
/// <item>gb-&lt;slug&gt;--next: a deploy's new one, until it takes over;</item>
/// <item>gb-&lt;slug&gt;--prev: the one before, stopped, kept to go back to;</item>
/// <item>gb-&lt;slug&gt;--old: the one before that, while a deploy that replaces it isn't over.</item>
/// </list>
/// A slug never has "--" in it (its words are joined by one "-"), so no other app's container is called like these, and
/// each is a valid host name.
/// </summary>
public static class ServerNames
{
    /// <summary>Every container Gitberth makes is marked as Gitberth's.</summary>
    public const string ManagedLabel = "gitberth.managed";

    /// <summary>This Gitberth's install ID (a GUID made once, kept in its settings).</summary>
    public const string InstallLabel = "gitberth.install";

    /// <summary>The app's ID in this Gitberth.</summary>
    public const string AppLabel = "gitberth.app";

    /// <summary>The app's slug, for whoever reads the server.</summary>
    public const string SlugLabel = "gitberth.slug";

    /// <summary>The deploy that made the container.</summary>
    public const string DeploymentLabel = "gitberth.deployment";

    /// <summary>The template the container was made from.</summary>
    public const string TemplateLabel = "gitberth.template";

    /// <summary>The tag every container Gitberth makes on a server has.</summary>
    public const string Tag = "gitberth";

    private const string NextSuffix = "--next", PreviousSuffix = "--prev", OldSuffix = "--old";

    /// <summary>The one that runs: gb-&lt;slug&gt;.</summary>
    public static string Current(string slug) => $"gb-{slug}";

    /// <summary>A deploy's new container, until it takes over.</summary>
    public static string Next(string slug) => Current(slug) + NextSuffix;

    /// <summary>The one before, kept stopped to go back to.</summary>
    public static string Previous(string slug) => Current(slug) + PreviousSuffix;

    /// <summary>The one before that, while the deploy that replaces it isn't over.</summary>
    public static string Old(string slug) => Current(slug) + OldSuffix;

    /// <summary>The labels that say a container is the app's: managed, the install and the app's IDs, and its slug.</summary>
    public static Dictionary<string, string> LabelsOf(ServerAppRef app) => new(StringComparer.Ordinal)
    {
        [ManagedLabel] = "true",
        [InstallLabel] = app.InstallId,
        [AppLabel] = app.AppId.ToString(CultureInfo.InvariantCulture),
        [SlugLabel] = app.Slug,
    };

    /// <summary>Whether labels say the container is the app's: this install's, and that app's.</summary>
    public static bool IsApps(IReadOnlyDictionary<string, string> labels, ServerAppRef app) =>
        labels.GetValueOrDefault(InstallLabel) == app.InstallId && app.InstallId.Length > 0
        && labels.GetValueOrDefault(AppLabel) == app.AppId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The ID of the app whose container the labels say it is, when they carry <paramref name="installId"/> (one of that
    /// Gitberth's apps' containers on a server); null for any other container, and for no install ID.
    /// </summary>
    public static int? AppOf(IReadOnlyDictionary<string, string> labels, string? installId) =>
        installId is { Length: > 0 } && labels.GetValueOrDefault(InstallLabel) == installId
        && int.TryParse(labels.GetValueOrDefault(AppLabel), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;

    /// <summary>
    /// What the app's templates are called: gitberth-&lt;slug&gt;-&lt;the install ID's first 8&gt;-, then the shipped image's
    /// first 12 hex digits and .tar. The install's part keeps another Gitberth's app of the same slug out of them.
    /// </summary>
    public static string TemplatePrefix(ServerAppRef app) => $"gitberth-{app.Slug}-{Short(app.InstallId, 8)}-";

    /// <summary>The template an image is shipped as (gitberth-shop-3f2a9c1d-0123456789ab.tar), from its ID (sha256:…).</summary>
    public static string TemplateFile(ServerAppRef app, string imageId) =>
        TemplatePrefix(app) + Short(imageId.StartsWith("sha256:", StringComparison.Ordinal) ? imageId["sha256:".Length..] : imageId, 12) + ".tar";

    // The first characters of an ID that are letters and digits, lower case.
    private static string Short(string id, int length)
    {
        var plain = new string([.. id.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit)]);
        return plain.Length > length ? plain[..length] : plain;
    }

    /// <summary>A network card address as Proxmox draws its own: BC:24:11 (its prefix), then three random bytes.</summary>
    public static string DrawMac()
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(3);
        return $"BC:24:11:{bytes[0]:X2}:{bytes[1]:X2}:{bytes[2]:X2}";
    }

    /// <summary>Whether a text is a network card address as Gitberth keeps one: six pairs of hex digits, upper case, with colons.</summary>
    public static bool IsMac(string? text) =>
        text is { Length: 17 } && Enumerable.Range(0, 17).All(i => i % 3 == 2 ? text[i] == ':' : char.IsAsciiHexDigitUpper(text[i]) || char.IsAsciiDigit(text[i]));
}
