using System.Globalization;

namespace Gitberth.Engines;

/// <summary>
/// An app as an engine's deploys face (<see cref="IEngineDeploys"/>) knows it: its ID and slug, and this Gitberth's install
/// ID. Every container made for the app carries all three in its labels, and the face changes no container that doesn't.
/// </summary>
/// <param name="Member">
/// One of the app's databases on its server, a container of its own beside the app's ("postgres", "redis"); null for the
/// app's own containers. A member's container carries it in its labels too (<see cref="ServerNames.MemberLabel"/>), so the
/// app's own swap, removal and checks never see it, and its own face sees nothing else.
/// </param>
public sealed record ServerAppRef(int AppId, string Slug, string InstallId, string? Member = null);

/// <summary>One of a container's volumes: its key in the container (mp0), the volume itself, and where it's mounted.</summary>
/// <param name="Volume">The engine's name for the volume (local-lvm:vm-9001-disk-1): it moves with the volume from one container to another.</param>
public sealed record ServerVolume(string Key, string Volume, string Path, bool ReadOnly);

/// <summary>One of an app's containers on a server, as its configuration and its labels say.</summary>
/// <param name="Vmid">Its number on the server.</param>
/// <param name="Name">Its host name, which says what it is to the app (<see cref="ServerNames"/>).</param>
/// <param name="Running">Whether it runs now, as the server says it there and then.</param>
/// <param name="Mac">Its network card's address.</param>
/// <param name="RootVolume">Its own disk (its root file system): it goes with the container.</param>
/// <param name="Held">Held for a move's or a save's copy of its files (<see cref="IEngineDeploys.HoldAsync"/>): its app doesn't start.</param>
public sealed record ServerContainer(int Vmid, string Name, bool Running, string Mac, IReadOnlyList<ServerVolume> Volumes, IReadOnlyDictionary<string, string> Labels,
    string? RootVolume = null, bool Held = false)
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
/// <param name="ReleaseFor">
/// The deploy whose release command its agent runs before the app (run.json's), once: its first start runs it, and the app
/// starts only when it worked. Null: the app starts at once (a restart's deploy, or an app without one).
/// </param>
/// <param name="Hold">
/// A restore's container: its agent starts the app (and its release command) only once Gitberth has put the app's data back
/// into its volumes and said so (<see cref="IEngineDeploys.LetStartAsync"/>), at its first start; later starts start it at once.
/// </param>
public sealed record ServerContainerSpec(string Name, string Template, string Mac, IReadOnlyList<string> Env, IReadOnlyDictionary<string, string> Labels,
    IReadOnlyList<(int Port, string Protocol)> Ports, string Image, int RootGiB, int? MemoryMib, double? Cpus, IReadOnlyList<NewVolume> NewVolumes,
    IReadOnlyList<string> Tags, string About, int? ReleaseFor = null, bool Hold = false);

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

    /// <summary>
    /// Every template there whose name carries this install's ID (<see cref="ServerNames.TemplateSlug"/>), whatever app of it
    /// it's of, a deleted one's too: for the disk clean-up, which deletes the ones no app of this install keeps. Never another
    /// install's, and never any other template.
    /// </summary>
    Task<IReadOnlyList<string>> InstallTemplatesAsync(string installId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);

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

    /// <summary>
    /// The files at <paramref name="path"/> in one of the app's containers, which runs, as a tar through its agent (a folder's
    /// entries start with its name), streamed: a save's copy of a volume. With <paramref name="pauseApp"/> its agent pauses
    /// the app for exactly the copy, as Docker pauses a container for this host's saves.
    /// </summary>
    Task<Stream> ReadFilesAsync(ServerAppRef app, int vmid, string path, bool pauseApp, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} can't copy files out of a container.");

    /// <summary>A tar extracted into the folder <paramref name="path"/> of one of the app's containers, which runs, through its agent: a restore's data.</summary>
    Task WriteFilesAsync(ServerAppRef app, int vmid, string path, Stream tar, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} can't copy files into a container.");

    /// <summary>
    /// A command in one of the app's containers, which runs, through its agent: its variables in its environment (never on
    /// its command line), <paramref name="stdin"/> fed to it, its stdout written to <paramref name="stdout"/> as it comes.
    /// </summary>
    Task<Backup.ExecResult> ExecAsync(ServerAppRef app, int vmid, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin,
        Stream? stdout, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} can't run a command in a container.");

    /// <summary>
    /// Lets one of the app's containers made with <see cref="ServerContainerSpec.Hold"/>, which runs, start its app: its data is
    /// back (its agent's POST /gitberth/start). From then on every start of it starts the app at once.
    /// </summary>
    Task LetStartAsync(ServerAppRef app, int vmid, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} can't hold a container's app.");

    /// <summary>
    /// What one of the app's containers, which is stopped, does at its next starts: held for a move's or a save's copy of its
    /// files (<paramref name="heldFor"/>, a number of the copy's own: its agent answers, so its files can be read, and its app
    /// doesn't start, whatever held it before), or its app at once (null), as a container that has run its app once does.
    /// Whether it was held for such a copy.
    /// </summary>
    Task<bool> HoldAsync(ServerAppRef app, int vmid, int? heldFor, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} can't hold a container's app.");

    /// <summary>
    /// Sets one of the app's containers (or one of its databases') aside: a restore's Replace keeps what the app had there
    /// until the restored app works. It's stopped (cleanly within <paramref name="stopSeconds"/>), called
    /// gb-&lt;slug&gt;--aside, doesn't start when the server boots, and its member becomes <see cref="ServerNames.Aside"/>,
    /// so the app's own faces, swap and checks no longer see it; its labels keep what it was (<see cref="ServerNames.AsideLabel"/>).
    /// </summary>
    Task SetAsideAsync(ServerAppRef app, int vmid, int stopSeconds, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} can't set a container aside.");

    /// <summary>
    /// Brings back one of the app's containers set aside (<see cref="SetAsideAsync"/>; <paramref name="app"/>'s member is
    /// ignored): its member, name and start at boot as they were. The container then, as its member's face sees it, and
    /// whether it ran when it was set aside (nothing is started here).
    /// </summary>
    Task<(ServerContainer Container, bool Ran)> BringBackAsync(ServerAppRef app, int vmid, CancellationToken ct = default) =>
        throw new NotSupportedException($"{Name} can't bring a container back.");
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

    /// <summary>
    /// The app's own command, as its run.json has Gitberth's agent start it (its entrypoint and command, as a JSON array of
    /// words): what its container's command is said to be, rather than the agent's line Proxmox keeps.
    /// </summary>
    public const string CommandLabel = "gitberth.command";

    /// <summary>
    /// The label on one of an app's databases on its server ("postgres", "redis"), next to the app's own: the same label an
    /// app's own Redis has on this host (Databases.DatabaseNames.MemberLabel).
    /// </summary>
    public const string MemberLabel = "gitberth.database";

    /// <summary>
    /// The member of an app's container a restore's Replace set aside (<see cref="IEngineDeploys.SetAsideAsync"/>): the app's
    /// own and its databases' faces don't see it, nor its swap or its checks.
    /// </summary>
    public const string Aside = "aside";

    /// <summary>What a container set aside was, "member|name|onboot|ran" (the app's own has no member): what bringing it back restores.</summary>
    public const string AsideLabel = "gitberth.aside";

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

    /// <summary>One of the app's databases on its server: gb-&lt;slug&gt;--postgres, gb-&lt;slug&gt;--redis.</summary>
    public static string Member(string slug, string member) => $"{Current(slug)}--{member}";

    /// <summary>The labels that say a container is the app's: managed, the install and the app's IDs, and its slug.</summary>
    public static Dictionary<string, string> LabelsOf(ServerAppRef app)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ManagedLabel] = "true",
            [InstallLabel] = app.InstallId,
            [AppLabel] = app.AppId.ToString(CultureInfo.InvariantCulture),
            [SlugLabel] = app.Slug,
        };
        if (app.Member is { } member) labels[MemberLabel] = member;
        return labels;
    }

    /// <summary>
    /// Whether labels say the container is the app's: this install's, and that app's; one of its databases' only for that
    /// database's face (<see cref="ServerAppRef.Member"/>), and the app's own only for the app's.
    /// </summary>
    public static bool IsApps(IReadOnlyDictionary<string, string> labels, ServerAppRef app) =>
        labels.GetValueOrDefault(InstallLabel) == app.InstallId && app.InstallId.Length > 0
        && labels.GetValueOrDefault(AppLabel) == app.AppId.ToString(CultureInfo.InvariantCulture)
        && labels.GetValueOrDefault(MemberLabel) == app.Member;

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
    /// <remarks>
    /// One of its databases' is gitberth-&lt;slug&gt;--&lt;member&gt;-…: never the app's own nor any other app's (a slug has no
    /// "--"), and never a name <see cref="TemplateSlug"/> reads, so the disk clean-up leaves it to the database's own make,
    /// which deletes it as soon as its container is made.
    /// </remarks>
    public static string TemplatePrefix(ServerAppRef app) => $"gitberth-{app.Slug}{(app.Member is { } member ? "--" + member : "")}-{Short(app.InstallId, 8)}-";

    /// <summary>
    /// The slug of the app a template is of, when its name is one <see cref="TemplateFile"/> makes for this install
    /// (gitberth-&lt;slug&gt;-&lt;the install ID's first 8&gt;-&lt;the image's first 12&gt;.tar, with or without its storage's
    /// "local:vztmpl/"); null for any other name: another install's, or a template that isn't Gitberth's.
    /// </summary>
    public static string? TemplateSlug(string template, string installId)
    {
        var name = template[(template.LastIndexOf('/') + 1)..];
        if (installId.Length == 0 || !name.StartsWith("gitberth-", StringComparison.Ordinal) || !name.EndsWith(".tar", StringComparison.Ordinal)) return null;
        var parts = name["gitberth-".Length..^".tar".Length].Split('-');
        if (parts.Length < 3 || parts[^2] != Short(installId, 8) || parts[^1] is not { Length: >= 1 and <= 12 } image || !image.All(IsLowerAlnum)) return null;
        var slug = string.Join('-', parts[..^2]);
        return slug.Length > 0 && parts[..^2].All(p => p.Length > 0 && p.All(IsLowerAlnum)) ? slug : null;

        static bool IsLowerAlnum(char c) => char.IsAsciiDigit(c) || char.IsAsciiLetterLower(c);
    }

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
