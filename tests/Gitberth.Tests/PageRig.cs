using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Gitberth.Agents;
using Gitberth.Apps;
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
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;

namespace Gitberth.Tests;

/// <summary>
/// A page or component of Gitberth's, rendered by bUnit as the app shows it: MudBlazor's services, and its popover, dialog
/// and snackbar providers as MainLayout has them (so a page's dialogs and menus open, in <see cref="Layer"/>); JS interop
/// in loose mode (every call answers its default, and is kept in <c>JSInterop.Invocations</c>); and every service
/// Program.cs registers. Those are <see cref="AppsRig"/>'s where it has one (CT 101's containers from the fixtures,
/// answered alike by the Engine API and the docker CLI, and a SQLite database with orb and kanban), the rest built from
/// them as the app builds them, with the host's /proc files from the fixtures and the network as <see cref="Http"/>
/// answers it (404 unless a test says otherwise). Nothing leaves the process and nothing runs in the background: no
/// hosted service is started.
/// </summary>
/// <remarks>
/// A test changes what the services see through the rig (<c>Rig.Engine</c>, <c>Rig.Settings</c>, <see cref="Http"/>,
/// <see cref="Scanner"/>), or registers its own service in <c>Services</c> before the first render. Child components a
/// test isn't about can be stubbed: <c>ComponentFactories.AddStub&lt;GitLabSection&gt;()</c>.
/// </remarks>
internal sealed class PageRig : BunitContext
{
    private readonly List<(Severity Severity, string Text)> _said = [];
    private readonly HashSet<Snackbar> _seen = [];

    public PageRig()
    {
        Http = new FakeHttp();
        Rig = new AppsRig(Http);
        // The host's network, read as on CT 101: its /proc files from the fixtures (no helper container is run).
        Scanner = new HostScanner(Rig.Home, Rig.Options, NullLogger<HostScanner>.Instance)
        {
            InContainer = false, OnLinux = true, ReadFile = path => Proc.GetValueOrDefault(path),
        };
        JSInterop.Mode = JSRuntimeMode.Loose;
        AddServices(Services);
        // Move in's hosts are off until Settings › Features turns them on: on here, so the pages that use them can be
        // tested; the tests of the switch itself turn them off first (MoveInFeaturesTests).
        Rig.Settings.SetAsync(SettingKeys.MoveInHosts, AllMoveInHosts).GetAwaiter().GetResult();
    }

    /// <summary>The setting's value with every Move in host on.</summary>
    public const string AllMoveInHosts = "vercel,netlify,heroku,render,railway,fly,repo";

    /// <summary>CT 101's containers and the database every service here uses.</summary>
    public AppsRig Rig { get; }

    /// <summary>The network: GitHub's, Cloudflare's and the registries' answers, and every request made.</summary>
    public FakeHttp Http { get; }

    /// <summary>The host's network as the pages read it (CT 101's /proc files).</summary>
    public HostScanner Scanner { get; }

    /// <summary>The host's /proc files the scanner reads, by path (CT 101's from the fixtures); a test may change them.</summary>
    public Dictionary<string, string> Proc { get; } = DockerFixtures.ProcFiles();

    /// <summary>The audit log, in memory: what the page recorded.</summary>
    public Gitberth.Audit.AuditLog Audit { get; } = new();

    /// <summary>
    /// How Settings › Engines reads a server's certificate: the stand-in server's own (its fingerprint, as Proxmox would
    /// show it), unless a test says otherwise.
    /// </summary>
    public Func<string, CancellationToken, Task<Gitberth.Engines.Proxmox.ProxmoxCertificate>> Certificate { get; set; } = (_, _) =>
        Task.FromResult(new Gitberth.Engines.Proxmox.ProxmoxCertificate(Gitberth.Tests.Engines.Proxmox.ProxmoxStandIn.Fingerprint, "CN=pve.test", "CN=Proxmox Virtual Environment",
            new DateTime(2027, 12, 18, 10, 38, 19, DateTimeKind.Utc)));

    /// <summary>MudBlazor's snackbars. Asking for it (or for any service) builds the services: register a test's own first.</summary>
    public ISnackbar Snackbar
    {
        get
        {
            if (_snackbar is null)
            {
                _snackbar = Services.GetRequiredService<ISnackbar>();
                _snackbar.OnSnackbarsUpdated += Heard;
            }
            return _snackbar;
        }
    }

    private ISnackbar? _snackbar;

    /// <summary>Every snackbar the page showed since it was shown, in order (they go after a few seconds; these stay).</summary>
    public IReadOnlyList<(Severity Severity, string Text)> Said
    {
        get
        {
            lock (_said) return [.. _said];
        }
    }

    /// <summary>The texts of <see cref="Said"/>.</summary>
    public IReadOnlyList<string> Snacks => Said.Select(s => s.Text).ToList();

    /// <summary>MudBlazor's providers, as MainLayout has them: the dialogs, menus and snackbars a page opens show here.</summary>
    public IRenderedComponent<IComponent> Layer => _layer ??= Render(Providers);

    private IRenderedComponent<IComponent>? _layer;

    public BunitNavigationManager Nav => Services.GetRequiredService<BunitNavigationManager>();

    /// <summary>The component, rendered beside MudBlazor's providers (<see cref="Layer"/>), with the parameters given.</summary>
    public IRenderedComponent<T> Show<T>(Action<ComponentParameterCollectionBuilder<T>>? parameters = null) where T : IComponent
    {
        _ = Snackbar;
        _ = Layer;
        return Render<T>(parameters ?? (_ => { }));
    }

    /// <summary>
    /// What an element says, as someone reads it: each piece of text on its own, one space between pieces (so "Host
    /// ports" and "70" in two spans read "Host ports 70"), none before a comma or a full stop, and nothing marked
    /// aria-hidden (decoration such as an app's logo, whose monogram depends on what else the app's image is known as).
    /// </summary>
    public static string Text(IElement element) => System.Text.RegularExpressions.Regex.Replace(
        string.Join(' ', element.GetDescendants().OfType<IText>().Where(t => !Hidden(t, element))
            .Select(t => string.Join(' ', t.Data.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))).Where(t => t.Length > 0)),
        @" (?=[,.:;)])", "");

    // Inside something aria-hidden, below the element asked about.
    private static bool Hidden(INode node, IElement within)
    {
        for (var e = node.ParentElement; e is not null && e != within; e = e.ParentElement)
            if (e.GetAttribute("aria-hidden") == "true") return true;
        return false;
    }

    /// <summary>The button whose own text is <paramref name="text"/> (its icon and tip aside), in the page or a dialog.</summary>
    public static IElement Button<T>(IRenderedComponent<T> where, string text) where T : IComponent => Pick(where.FindAll("button"), text);

    /// <summary>The button whose own text is <paramref name="text"/>, within part of a page (a section, a row).</summary>
    public static IElement Button(IElement within, string text) => Pick(within.QuerySelectorAll("button"), text);

    private static IElement Pick(IEnumerable<IElement> buttons, string text)
    {
        var all = buttons.ToList();
        return all.FirstOrDefault(b => b.TextContent.Trim() == text)
            ?? throw new InvalidOperationException($"No button says \"{text}\". Buttons: {string.Join(", ", all.Select(b => $"\"{b.TextContent.Trim()}\""))}");
    }

    private static void Providers(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder b)
    {
        b.OpenComponent<MudPopoverProvider>(0);
        b.CloseComponent();
        b.OpenComponent<MudDialogProvider>(1);
        b.AddAttribute(2, nameof(MudDialogProvider.MaxWidth), MaxWidth.Small);
        b.AddAttribute(3, nameof(MudDialogProvider.FullWidth), true);
        b.AddAttribute(4, nameof(MudDialogProvider.CloseOnEscapeKey), true);
        b.CloseComponent();
        b.OpenComponent<MudSnackbarProvider>(5);
        b.CloseComponent();
    }

    private void Heard()
    {
        lock (_said)
            foreach (var shown in _snackbar!.ShownSnackbars)
                if (_seen.Add(shown))
                    _said.Add((shown.Severity, shown.Message ?? ""));
    }

    /// <summary>The services Program.cs registers, on the rig's: the same types, built the same way.</summary>
    private void AddServices(BunitServiceProvider services)
    {
        var rig = Rig;
        services.AddLogging();
        services.AddMudServices(config =>
        {
            config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomRight;
            config.SnackbarConfiguration.ShowCloseIcon = true;
            config.SnackbarConfiguration.VisibleStateDuration = 4000;
            config.SnackbarConfiguration.PreventDuplicates = false;
            // Past MudBlazor's 5 at once the rest wait their turn unshown, and Said only hears the shown ones: here every
            // one shows, so a test that says a lot in a few seconds hears each.
            config.SnackbarConfiguration.MaxDisplayedSnackbars = 1000;
        });
        services.AddHttpContextAccessor();
        services.AddSingleton<IHostApplicationLifetime>(new Running());
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<IHttpClientFactory>(Http);

        // The rig's own.
        services.AddSingleton(rig.Options);
        services.AddSingleton(rig.Db);
        services.AddSingleton(rig.Protector);
        services.AddSingleton(rig.Settings);
        services.AddSingleton(rig.Api);
        services.AddSingleton(rig.Cli);
        // Settings › System's Docker calls: none counted unless a test counts some.
        services.AddSingleton(new Gitberth.Docker.DockerCalls());
        // The engines, as Program.cs has them: this host's, and the Proxmox servers a test adds (Rig.AddServerAsync), whose
        // checks reach the rig's stand-in server and read the certificate the test gives (Certificate). No face of an engine
        // is handed out on its own. This host's is over the clients given here: a test's own DockerApi or DockerCli, when it
        // gives one, is what it reaches.
        services.AddSingleton(sp => sp.GetRequiredService<DockerApi>() is var api && sp.GetRequiredService<DockerCli>() is var cli
            && ReferenceEquals(api, rig.Api) && ReferenceEquals(cli, rig.Cli) ? rig.Home : new Gitberth.Engines.HomeEngine(api, cli, new DockerEngine(api)));
        services.AddSingleton(rig.Engines);
        services.AddSingleton<Gitberth.Engines.IEngines>(sp => sp.GetRequiredService<Gitberth.Engines.HomeEngine>() is var home && !ReferenceEquals(home, rig.Home)
            ? new OverHome(home, rig.Engines) : rig.Engines);
        services.AddSingleton(rig.Servers);
        services.AddSingleton(sp => new Gitberth.Engines.EngineSettings(rig.Db, rig.Protector, rig.Engines, Audit)
        {
            Handler = _ => rig.Proxmox,
            ReadCertificate = (address, ct) => Certificate(address, ct),
        });
        services.AddSingleton<EngineContainerActions>();
        services.AddSingleton<Gitberth.Engines.EngineFollower>();
        services.AddSingleton(rig.Domains);
        // Password protection (D1): the Network tab's Protection card and a site's Password.
        services.AddSingleton(new Gitberth.Protection.ProtectionService(rig.Db, new Gitberth.Protection.ProtectionKeys(rig.Settings), rig.Protector,
            new Gitberth.Protection.ProtectionThrottle(), rig.Domains, NullLogger<Gitberth.Protection.ProtectionService>.Instance, Audit));
        services.AddSingleton(rig.Health);
        services.AddSingleton(rig.Titles);
        services.AddSingleton(rig.Restarts);
        services.AddSingleton(rig.ContainerLocks);
        services.AddSingleton(rig.AppLocks);
        services.AddSingleton(rig.Network);
        services.AddSingleton(rig.Apps);
        services.AddSingleton(rig.Book);
        services.AddSingleton(rig.Store);
        services.AddSingleton(rig.Events);
        services.AddSingleton(rig.Stats);
        services.AddSingleton<IChangeJournal>(rig.Journal);
        services.AddSingleton(rig.Activity);
        services.AddSingleton(rig.Catalog);
        services.AddSingleton(rig.Databases);
        services.AddSingleton(rig.Pipeline);
        services.AddSingleton(rig.Hub);
        services.AddSingleton(rig.RepoVariables);
        services.AddSingleton(rig.Queue);
        services.AddSingleton(rig.Actions);
        services.AddSingleton(rig.Containers);
        services.AddSingleton(rig.PreviewGate);
        services.AddSingleton(Scanner);
        services.AddSingleton(Audit);
        services.AddSingleton(Gitberth.Help.HelpDocs.Bundled);
        services.AddSingleton(Gitberth.Help.TipCatalog.Bundled);
        services.AddSingleton(Gitberth.Templates.TemplateCatalog.Bundled);

        // The rest, as Program.cs has them.
        services.AddSingleton<Gitberth.Audit.AuditSettings>();
        services.AddSingleton<Gitberth.Audit.ExpectedChanges>();
        services.AddSingleton<LoginThrottle>();
        services.AddSingleton<UserAccounts>();
        services.AddSingleton<TwoStep>();
        services.AddSingleton<SignInSteps>();
        services.AddSingleton<Passkeys>();
        services.AddSingleton<OAuthSignIn>();
        services.AddSingleton<AdminAuthService>();
        services.AddSingleton<GitHubApi>();
        services.AddSingleton<CloudflareApi>();
        services.AddSingleton<TunnelLocator>();
        services.AddSingleton<EdgeService>();
        services.AddSingleton<GitClient>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<SelfContainer>(sp, sp.GetRequiredService<Gitberth.Engines.HomeEngine>().Cli));
        services.AddSingleton<HostGuard>();
        services.AddSingleton<Gitberth.Compose.ComposeRunner>();
        services.AddSingleton<Gitberth.Compose.ComposeApps>();
        services.AddSingleton<ProjectAnalyzer>();
        services.AddSingleton<Gitberth.Railpack.RailpackPlanner>();
        services.AddSingleton<Gitberth.Railpack.IRailpackPlanner>(sp => sp.GetRequiredService<Gitberth.Railpack.RailpackPlanner>());
        services.AddSingleton<Gitberth.Railpack.RailpackBuildKit>();
        services.AddSingleton<Gitberth.Railpack.IRailpackBuildKit>(sp => sp.GetRequiredService<Gitberth.Railpack.RailpackBuildKit>());
        services.AddSingleton<GitHubWrites>();
        services.AddSingleton<GitHubIntegrationState>();
        services.AddSingleton<GitLabApi>();
        services.AddSingleton<GitLabIntegrationState>();
        services.AddSingleton<GitLabSettings>();
        services.AddSingleton<GitTokens>();
        services.AddSingleton<GitHostStore>();
        services.AddSingleton<GitHostStates>();
        services.AddSingleton<GiteaApi>();
        services.AddSingleton<BitbucketApi>();
        services.AddSingleton<GitHostSettings>();
        services.AddSingleton<GitHostWebhookEndpoint>();
        services.AddSingleton<GitHubReporter>();
        services.AddSingleton<Gitberth.Analytics.AnalyticsStore>();
        services.AddSingleton<Gitberth.Analytics.AnalyticsCounter>();
        services.AddSingleton<Gitberth.Analytics.AnalyticsQueries>();
        services.AddSingleton<NotificationSettings>();
        services.AddSingleton<IMailer, SmtpMailer>();
        services.AddSingleton<NotificationSender>();
        services.AddSingleton<Notifier>();
        services.AddSingleton<DeployNotifier>();
        services.AddSingleton<IDeployReporter>(sp => new DeployReporters(
            [sp.GetRequiredService<GitHubReporter>(), sp.GetRequiredService<DeployNotifier>()], NullLogger<DeployReporters>.Instance));
        services.AddSingleton<ContainerAlerts>();
        services.AddSingleton<WebhookThrottle>();
        services.AddSingleton<GitHubWebhookEndpoint>();
        services.AddSingleton<GitLabWebhookEndpoint>();
        services.AddSingleton<WebhookKeeper>();
        services.AddSingleton<BuildxBuilderCache>();
        services.AddSingleton<BuildCache>();
        services.AddSingleton<WatchState>();
        services.AddSingleton<HostPortMap>();
        services.AddSingleton(sp => new Lazy<HostPortMap>(sp.GetRequiredService<HostPortMap>));
        services.AddSingleton(sp => new Lazy<AppActions>(sp.GetRequiredService<AppActions>));
        services.AddSingleton<HostHelpers>();
        services.AddSingleton<IHostPortProbe>(sp => sp.GetRequiredService<HostHelpers>());
        services.AddSingleton<ILanCheck>(sp => sp.GetRequiredService<HostHelpers>());
        services.AddSingleton<IHostPortChecks, HostPortChecks>();
        services.AddSingleton<INameCheck, NameCheck>();
        services.AddSingleton<IContainerUsers>(sp => sp.GetRequiredService<ContainerService>());
        services.AddSingleton<PortChanger>();
        services.AddSingleton(sp => new Lazy<PortChanger>(sp.GetRequiredService<PortChanger>));
        services.AddSingleton<ContainerUpdater>();
        services.AddSingleton<IHealthProbe, HealthProbe>();
        services.AddSingleton<AppSettingsService>();
        services.AddSingleton(_ => new Gitberth.Backup.RestoreGate(rig.Options));
        services.AddSingleton<Gitberth.Backup.BackupService>();
        services.AddSingleton<Gitberth.Backup.IBackupService>(sp => sp.GetRequiredService<Gitberth.Backup.BackupService>());
        services.AddSingleton<Gitberth.Backup.RestoreService>();
        services.AddSingleton<Gitberth.Backup.IRestoreService>(sp => sp.GetRequiredService<Gitberth.Backup.RestoreService>());
        services.AddSingleton<Gitberth.Backup.AutoDestinations>();
        services.AddSingleton<Gitberth.Backup.AutoBackups>();
        services.AddSingleton<RegistryService>();
        services.AddSingleton<ImageService>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<IHookUpdates>(sp => sp.GetRequiredService<UpdateService>());
        services.AddSingleton<UpdateGitberth>();
        services.AddSingleton<UpdateLooks>();
        services.AddSingleton<AppCreator>();
        services.AddSingleton<GitAppFactory>();
        services.AddSingleton<Gitberth.MoveIn.MoveInService>();
        services.AddSingleton<Gitberth.MoveIn.MoveInFeatures>();
        services.AddSingleton<UploadStore>();
        services.AddSingleton<UploadApps>();
        services.AddSingleton<Gitberth.Sites.ISitesEdge, Gitberth.Sites.SitesEdge>();
        services.AddSingleton<Gitberth.Sites.SiteService>();
        services.AddSingleton<Gitberth.Guests.GuestPasses>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton(sp => new Lazy<AppCatalog>(sp.GetRequiredService<AppCatalog>));
        services.AddSingleton(sp => new OneOffRunner(sp.GetRequiredService<Gitberth.Engines.HomeEngine>(), rig.Options, NullLogger<OneOffRunner>.Instance));
        services.AddSingleton<ReleaseCommands>();
        services.AddSingleton(sp => new Lazy<ReleaseCommands>(sp.GetRequiredService<ReleaseCommands>));
        services.AddSingleton<CommandJobs>();
        // What's wrong with an app and its fixes.
        services.AddSingleton<VolumeKeeper>();
        services.AddSingleton<Gitberth.Diagnosis.AppDoctor>();
        services.AddSingleton(_ => new Gitberth.Workbench.WorkbenchTickets());
        services.AddSingleton<Gitberth.Workbench.TerminalSessions>();
        services.AddSingleton<Gitberth.Workbench.AppFiles>();
        services.AddSingleton<Gitberth.Workbench.ConfigFiles>();
        services.AddSingleton<Gitberth.Logs.LogStore>();
        services.AddSingleton<Gitberth.Logs.LogSettings>();
        services.AddSingleton<Gitberth.Logs.LogShipper>();
        services.AddSingleton<Gitberth.Notes.NotesService>();
        services.AddSingleton<Gitberth.Notes.SignInWatcher>();
        services.AddSingleton<Gitberth.Logs.LogCollector>();
        services.AddSingleton<Gitberth.SharedVariables.SharedStore>();
        services.AddSingleton<Gitberth.SharedVariables.SharedVariableService>();
        services.AddSingleton<DeployHooks>();
        services.AddSingleton<DeployHookEndpoint>();
        services.AddSingleton(sp => new Lazy<ContainerService>(sp.GetRequiredService<ContainerService>));
        services.AddSingleton(sp => new Lazy<AppSettingsService>(sp.GetRequiredService<AppSettingsService>));
        services.AddSingleton(sp => new Lazy<UpdateService>(sp.GetRequiredService<UpdateService>));
        services.AddSingleton<NetworkKeeper>();
        services.AddSingleton<ContainerPortNotes>();
        services.AddSingleton<LanAddresses>();
        services.AddSingleton<CronScheduler>();
        services.AddSingleton<RestartScheduler>();
        services.AddSingleton<GitHubPulls>();
        services.AddSingleton<Gitberth.Previews.PreviewService>();
        services.AddSingleton<Gitberth.Previews.EnvironmentActions>();
        services.AddSingleton(sp => new Lazy<ImageService>(sp.GetRequiredService<ImageService>));
        services.AddSingleton(sp => new Lazy<AppCreator>(sp.GetRequiredService<AppCreator>));
        services.AddSingleton<Gitberth.Databases.DatabaseServers>();
        services.AddSingleton(sp => new Lazy<Gitberth.Databases.DatabaseService>(sp.GetRequiredService<Gitberth.Databases.DatabaseService>));
        services.AddSingleton<Gitberth.Templates.TemplateInstaller>();
        services.AddSingleton<Gitberth.Templates.TemplateBuiltIns>();
        services.AddSingleton<DownStates>();
        services.AddSingleton<DownWatcher>();
        services.AddSingleton<Gitberth.Uptime.UptimeCertificates>();
        services.AddSingleton<Gitberth.Uptime.UptimeChecker>();
        services.AddSingleton<Gitberth.Uptime.UptimeStore>();
        services.AddSingleton<Gitberth.Uptime.UptimeMonitor>();
        services.AddSingleton<Gitberth.Uptime.UptimeSettings>();
        services.AddSingleton<Gitberth.Public.StatusPage>();
        services.AddSingleton<Gitberth.Public.PublicPages>();
        services.AddSingleton<StartupTasks>();
        // AddGitberthAgents' services, without its sign-in schemes and the MCP server (no endpoint is served here).
        services.AddSingleton<ApiTokens>();
        services.AddSingleton<ApiTokenThrottle>();
        services.AddSingleton<ToolDenials>();
        services.AddSingleton<AgentContext>();
        foreach (var type in ToolCatalog.Types) services.AddSingleton(type);
        services.AddSingleton<AttentionBoard>();
        services.AddSingleton<HealthRules>();
        services.AddSingleton<ResourceAlerts>();
        // AddAppKeeper, AddDiskCare and AddCredentialWatch's services, without their hosted services.
        services.AddSingleton<KeeperSettings>();
        services.AddSingleton<AppKeeper>();
        services.AddSingleton<UnhealthyRestarts>();
        services.AddSingleton<DiskSettings>();
        services.AddSingleton<DiskCleanup>();
        services.AddSingleton<CredentialSignals>();
        services.AddSingleton<CredentialWatch>();
    }

    // The rig's engines, with this host's over the clients a test gave in place of the rig's.
    private sealed class OverHome(Gitberth.Engines.HomeEngine home, Gitberth.Engines.IEngines inner) : Gitberth.Engines.IEngines
    {
        public Gitberth.Engines.HomeEngine Home => home;
        public IReadOnlyList<Gitberth.Engines.IEngine> All => [home, .. inner.All.Where(e => !ReferenceEquals(e, inner.Home))];
        public Gitberth.Engines.IEngine? Get(string id) => id == Gitberth.Engines.HomeEngine.HomeId ? home : inner.Get(id);
        public Gitberth.Engines.IEngine For(AppDefinition app) => app.EngineId is null ? home : inner.For(app);
        public event Action? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
    }

    private bool _disposed;

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_disposed) return;
        _disposed = true;
        if (_snackbar is not null) _snackbar.OnSnackbarsUpdated -= Heard;
        await base.DisposeAsyncCore();
        Rig.Dispose();
    }

    // Some services only dispose asynchronously (AppFiles): a plain `using` disposes them as `await using` does.
    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeAsyncCore().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    /// <summary>
    /// Clicks it as someone would: a disabled control can't be clicked (bUnit would dispatch the click all the same).
    /// Awaits what the click does; one that opens a dialog finishes only once the dialog is answered.
    /// </summary>
    public static Task PressAsync(IElement control) => control.HasAttribute("disabled")
        ? throw new InvalidOperationException($"\"{control.TextContent.Trim()}\" is disabled: nobody can click it.")
        : control.ClickAsync(new MouseEventArgs());

    /// <summary>
    /// The control <paramref name="find"/> finds, clicked as someone clicks what the screen shows at that moment: found and
    /// clicked in one step on the renderer's thread. A page that renders again on its own (an event it heard, its timer, a
    /// load that ended) then can't give the control a new handler between the look and the click (bUnit's
    /// UnknownEventHandlerIdException), and a click while a render is under way waits for it to end instead of going
    /// beside it. Awaits what the click does (<see cref="PressAsync(IElement)"/>).
    /// </summary>
    public Task PressAsync(Func<IElement> find) => Renderer.Dispatcher.InvokeAsync(() => PressAsync(find()));

    /// <summary>Text typed (@oninput) into the field <paramref name="find"/> finds, found and typed into in one step (see <see cref="PressAsync(Func{IElement})"/>).</summary>
    public Task TypeAsync(Func<IElement> find, string value) => Renderer.Dispatcher.InvokeAsync(() => find().TypeAsync(value));

    /// <summary>A field changed (@onchange), found and changed in one step (see <see cref="PressAsync(Func{IElement})"/>).</summary>
    public Task ChangeToAsync(Func<IElement> find, string value) => Renderer.Dispatcher.InvokeAsync(() => find().ChangeToAsync(value));

    /// <summary>
    /// Waits for the render under way to end. A wait (WaitForAssertion, WaitForState) is answered as soon as the render it
    /// waited for has drawn what it looks for, while the renderer is still ending that render (its components' after-render
    /// work): a synchronous click, change or input made then is only queued, and returns before its handler has run.
    /// </summary>
    public static void Settle<T>(IRenderedComponent<T> cut) where T : IComponent => cut.InvokeAsync(() => { }).GetAwaiter().GetResult();

    /// <summary>Gitberth running: nothing stops it while a test does.</summary>
    private sealed class Running : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}

/// <summary>The page tests' way to use a control as someone would.</summary>
internal static class PageControls
{
    /// <summary><see cref="PageRig.PressAsync"/>: a click on what isn't disabled.</summary>
    public static Task PressAsync(this IElement control) => PageRig.PressAsync(control);

    /// <summary>
    /// A field changed (@onchange), awaiting what the change does: bUnit's own Change() doesn't wait for a handler that
    /// awaits (Docker, the database), so the next look could come before it's done.
    /// </summary>
    public static Task ChangeToAsync(this IElement field, string value) => field.ChangeAsync(new ChangeEventArgs { Value = value });

    /// <summary>Text typed (@oninput), awaiting what the input does (see <see cref="ChangeToAsync"/>).</summary>
    public static Task TypeAsync(this IElement field, string value) => field.InputAsync(new ChangeEventArgs { Value = value });
}
