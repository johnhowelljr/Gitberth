using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Security;
using Gitberth.Sources;
using Gitberth.Workbench;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The host is an Owner's and an Admin's (Act.Host, the security review of 2026-12-21: RG finding 1). What reaches it, read
/// from settings and from a container as Docker has it (HostReach); a Developer's terminal refused in a container that has
/// it; New app refusing a Developer what reaches it.
/// </summary>
public sealed class HostAccessTests : IDisposable
{
    private const string Data = "/var/lib/docker/volumes/gitberth_gitberth-data/_data";
    private static readonly Who Developer = new(6, "dev", UserRole.Developer);
    private static readonly Who Admin = new(2, "ada", UserRole.Admin);
    private const string HostRefusal = "Developers can't give an app access to the host, or change one that has it. An Owner or Admin can do it, or give you the Admin role.";

    private readonly AppsRig _rig = new();
    private readonly HostGuard _guard;
    private readonly TerminalSessions _terminals;

    public HostAccessTests()
    {
        var self = new SelfContainer(_rig.Cli, _rig.Options, NullLogger<SelfContainer>.Instance) { DataHostDir = Data };
        _guard = new HostGuard(_rig.Home, self, _rig.Options, NullLogger<HostGuard>.Instance);
        _terminals = new TerminalSessions(_rig.Engines, _rig.Catalog, new WorkbenchTickets(), _rig.Activity, NullLogger<TerminalSessions>.Instance, hostGuard: _guard);
    }

    public void Dispose() => _rig.Dispose();

    [Fact]
    public void Only_owners_and_admins_may_reach_the_host_and_a_guest_pass_never_does()
    {
        Assert.True(Rights.Allows(new Who(1, "admin", UserRole.Owner), Act.Host));
        Assert.True(Rights.Allows(Admin, Act.Host));
        Assert.False(Rights.Allows(Developer, Act.Host));
        Assert.False(Rights.Allows(new Who(5, "vic", UserRole.Viewer), Act.Host));
        // A container that reaches the host outlasts the pass, as a token or a new user would.
        Assert.False(Rights.Allows(Who.ForGuest("guest 3fa94c21"), Act.Host));
        Assert.Equal(HostRefusal, Rights.Refusal(Developer, Act.Host));
        Assert.Equal("Guests can't give an app access to the host, or change one that has it: sign in at Gitberth's own address for that.",
            Rights.Refusal(Who.ForGuest("guest 3fa94c21"), Act.Host));
    }

    [Fact]
    public void What_reaches_the_host_is_read_from_settings_with_gitberths_own_binds_left_out()
    {
        var context = new HostReachContext(Data, "shop", new Dictionary<string, string> { ["gitberth_gitberth-data"] = "gitberth" });
        var settings = new ContainerSettings
        {
            Mounts =
            [
                new(MountKind.Bind, "/var/run/docker.sock", "/var/run/docker.sock"),
                new(MountKind.Bind, "/", "/host", ReadOnly: true),
                new(MountKind.Volume, "gitberth_gitberth-data", "/data"),
                new(MountKind.Volume, "shop-data", "/var/lib/shop"),
                new(MountKind.Tmpfs, "", "/tmp"),
                // Gitberth's own: a config file (read-only) and the Compose app's own folders.
                new(MountKind.Bind, Data + "/configs/12/41", "/etc/app.yml", ReadOnly: true),
                new(MountKind.Bind, Data + "/compose/shop/data/uploads", "/uploads"),
                // Not its own: another app's folder, a config folder written to, a path that climbs out.
                new(MountKind.Bind, Data + "/compose/other/data", "/other"),
                new(MountKind.Bind, Data + "/configs/12/41", "/etc/rw.yml"),
                new(MountKind.Bind, Data + "/compose/shop/../../keys", "/keys", ReadOnly: true),
            ],
            Privileged = true,
            Devices = [new DeviceSetting("/dev/sda", "/dev/sda")],
            Gpus = "all",
            CapAdd = ["CAP_NET_BIND_SERVICE", "chown", "SYS_ADMIN", "ALL"],
            NetworkMode = "host",
            SecurityOpt = ["no-new-privileges:true", "apparmor=unconfined"],
            Sysctls = new Dictionary<string, string> { ["kernel.shmmax"] = "1" },
        };

        Assert.Equal(
        [
            "the host folder /var/run/docker.sock", "the host folder /, read-only", "the volume gitberth_gitberth-data, which gitberth uses with access to the host",
            $"the host folder {Data}/compose/other/data", $"the host folder {Data}/configs/12/41", $"the host folder {Data}/compose/shop/../../keys, read-only",
            "privileged mode", "the device /dev/sda", "GPUs (all)", "the capability SYS_ADMIN", "every capability (ALL)", "the host's network",
            "the security option apparmor=unconfined", "the kernel setting kernel.shmmax",
        ], HostReach.Of(settings, context));
        // Without Gitberth's data folder known, each bind counts; plain settings reach nothing.
        Assert.Contains($"the host folder {Data}/configs/12/41, read-only", HostReach.Of(settings));
        Assert.Empty(HostReach.Of(new ContainerSettings { NetworkMode = "gb-shop_default", CapDrop = ["ALL"], SecurityOpt = ["no-new-privileges"] }));
        Assert.Equal(["the network of the container gitberth"], HostReach.Of(new ContainerSettings { NetworkMode = "container:gitberth" }));
    }

    [Fact]
    public void What_a_container_reaches_is_read_from_its_inspect_namespaces_included()
    {
        var inspect = new JsonObject
        {
            ["Mounts"] = new JsonArray(
                new JsonObject { ["Type"] = "bind", ["Source"] = "/etc", ["Destination"] = "/host-etc", ["RW"] = false },
                new JsonObject { ["Type"] = "volume", ["Name"] = "media", ["Source"] = "/var/lib/docker/volumes/media/_data", ["Destination"] = "/media", ["RW"] = true }),
            ["HostConfig"] = new JsonObject
            {
                ["Privileged"] = false, ["NetworkMode"] = "bridge", ["PidMode"] = "host", ["IpcMode"] = "private", ["UTSMode"] = "", ["UsernsMode"] = "host",
                ["CgroupnsMode"] = "host", ["Devices"] = new JsonArray(new JsonObject { ["PathOnHost"] = "/dev/kvm", ["PathInContainer"] = "/dev/kvm" }),
                ["DeviceRequests"] = new JsonArray(new JsonObject { ["Count"] = -1 }), ["CapAdd"] = new JsonArray("NET_ADMIN"),
                ["SecurityOpt"] = new JsonArray("label=disable"), ["Sysctls"] = new JsonObject { ["net.ipv4.ip_forward"] = "1" },
            },
        };

        Assert.Equal(
        [
            "the host folder /etc, read-only", "the device /dev/kvm", "GPUs", "the capability NET_ADMIN", "the host's processes", "the host's user namespace",
            "the security option label=disable", "the kernel setting net.ipv4.ip_forward",
        ], HostReach.Of(inspect));
        Assert.Empty(HostReach.Of(DockerFixtures.Inspect("sample-index")));
        Assert.Equal(["the host folder /var/run/docker.sock"], HostReach.Of(DockerFixtures.Inspect("gitberth"), new HostReachContext(Data)));
    }

    [Fact]
    public async Task A_compose_service_sharing_another_services_network_is_the_apps_own_and_another_containers_isnt()
    {
        // network_mode: service:vpn is written by Docker as container:<the vpn service's ID>: the app's own, not the host's.
        _rig.Engine.AddLike("sample-index", "gb-media_vpn", new Dictionary<string, string> { ["gitberth.app"] = "media", ["gitberth.service"] = "vpn" });
        var vpn = (string)_rig.Engine.Inspect("gb-media_vpn")["Id"]!;
        _rig.Engine.AddLike("sample-index", "gb-media_web", new Dictionary<string, string> { ["gitberth.app"] = "media", ["gitberth.service"] = "web" });
        _rig.Engine.Inspect("gb-media_web")["HostConfig"]!["NetworkMode"] = "container:" + vpn;
        _rig.Engine.AddLike("sample-index", "gb-other");
        _rig.Engine.Inspect("gb-other")["HostConfig"]!["NetworkMode"] = "container:" + vpn;

        Assert.Empty(await _guard.OfContainerAsync("gb-media_web", "media"));
        Assert.Empty(await _guard.OfServicesAsync("media"));
        Assert.Equal([$"the network of the container {vpn}"], await _guard.OfContainerAsync("gb-other", null));
    }

    // A container besides CT 101's, made like sample-index, with these mounts added.
    private void Container(string name, params JsonObject[] mounts)
    {
        _rig.Engine.AddLike("sample-index", name);
        foreach (var mount in mounts)
        {
            ((JsonArray)(_rig.Engine.Inspect(name)["Mounts"] ??= new JsonArray())).Add(mount.DeepClone());
            ((JsonArray)(_rig.Engine.Listed(name)["Mounts"] ??= new JsonArray())).Add(mount.DeepClone());
        }
    }

    private static JsonObject Socket => new() { ["Type"] = "bind", ["Source"] = "/var/run/docker.sock", ["Destination"] = "/var/run/docker.sock", ["RW"] = true };

    private static JsonObject GitberthsData => new()
    {
        ["Type"] = "volume", ["Name"] = "gitberth_gitberth-data", ["Source"] = Data, ["Destination"] = "/srv/data", ["RW"] = true,
    };

    [Fact]
    public async Task A_developers_terminal_is_refused_in_a_container_that_has_the_host_and_an_admins_isnt()
    {
        // The review's way in: an app that mounts Docker's socket (Portainer, Watchtower), whose terminal ran docker exec in
        // Gitberth's own container; or one that mounts Gitberth's data volume (its database and keys).
        Container("portainer", Socket);
        Container("notes", GitberthsData);
        Container("plain");

        using (Rights.Begin(Developer))
        {
            var socket = await _terminals.IssueAsync("portainer", null, root: true, 120, 32, "dev");
            Assert.Equal(((string?)null, "portainer has access to the host (the host folder /var/run/docker.sock): only an Owner or Admin can open its terminal."),
                (socket.Ticket, socket.Problem));
            var data = await _terminals.IssueAsync("notes", null, root: false, 120, 32, "dev");
            Assert.Equal(((string?)null, "notes has access to the host (the volume gitberth_gitberth-data, which gitberth uses with access to the host): only an Owner or Admin "
                + "can open its terminal."), (data.Ticket, data.Problem));
            var plain = await _terminals.IssueAsync("plain", null, root: true, 120, 32, "dev");
            Assert.True(plain.Ticket is not null, plain.Problem);
        }
        using (Rights.Begin(Admin))
        {
            var admin = await _terminals.IssueAsync("portainer", null, root: true, 120, 32, "ada");
            Assert.True(admin.Ticket is not null, admin.Problem);
        }
    }

    // Gitberth's people as their rows keep them, for the Compose guard's question.
    private async Task<UserAccounts> PeopleAsync()
    {
        await using (var db = _rig.Db.CreateDbContext())
        {
            foreach (var (name, role) in new[] { ("ada", UserRole.Admin), ("dev", UserRole.Developer) })
                db.Users.Add(new GitberthUser { UserName = name, NormalizedName = name, DisplayName = name, Role = role, PasswordHash = "x", Stamp = name });
            await db.SaveChangesAsync();
        }
        var users = new UserAccounts(_rig.Db);
        await users.LoadAsync();
        return users;
    }

    // A Compose app whose web service mounts Docker's socket: its row, and its member's container.
    private async Task<int> ComposeAppAsync(string slug, bool git)
    {
        var id = await _rig.AddAsync(new AppDefinition
        {
            Name = slug, Slug = slug, Source = git ? AppSource.Git : AppSource.Compose, WebService = "web", Container = $"gb-{slug}_web",
            Owner = git ? "acme" : "", Repo = git ? slug : "", ComposeFile = git ? "compose.yaml" : null,
            ComposeYamlProtected = git ? null : _rig.Protector.Protect("services:\n  web:\n    image: docker:cli\n"),
        });
        _rig.Engine.AddLike("sample-index", $"gb-{slug}_web", new Dictionary<string, string> { ["gitberth.app"] = slug, ["gitberth.service"] = "web" });
        ((JsonArray)(_rig.Engine.Inspect($"gb-{slug}_web")["Mounts"] ??= new JsonArray())).Add(Socket);
        ((JsonArray)(_rig.Engine.Listed($"gb-{slug}_web")["Mounts"] ??= new JsonArray())).Add(Socket);
        return id;
    }

    /// <summary>
    /// Every place that gives an app access to the host, or reaches into one that has it, asks Rights for Act.Host: what a
    /// Developer is told there, and that an Admin isn't stopped. (Settings, New app's page and restores have their own tests.)
    /// </summary>
    [Theory]
    [InlineData("terminal")]
    [InlineData("config file added")]
    [InlineData("config file removed")]
    [InlineData("scheduled command added")]
    [InlineData("scheduled command changed")]
    [InlineData("release command")]
    [InlineData("inline Compose file")]
    [InlineData("Git Compose file")]
    [InlineData("New app's create")]
    [InlineData("Compose deploy")]
    public async Task Every_place_that_reaches_the_host_asks_for_it(string place)
    {
        Container("portainer", Socket);
        var self = new SelfContainer(_rig.Cli, _rig.Options, NullLogger<SelfContainer>.Instance) { DataHostDir = Data };
        var catalog = new Lazy<AppCatalog>(() => _rig.Catalog);
        var configs = new ConfigFiles(_rig.Db, _rig.Protector, self, _rig.Options, NullLogger<ConfigFiles>.Instance, catalog, hostGuard: _guard);
        var notifier = new Gitberth.Notifications.Notifier(new Gitberth.Notifications.NotificationSettings(_rig.Settings),
            new Gitberth.Notifications.NotificationSender(new ImageKit.NoHttp(), new Gitberth.Notifications.SmtpMailer()), _rig.Settings, NullLogger<Gitberth.Notifications.Notifier>.Instance);
        var runner = new Gitberth.Deploy.OneOffRunner(TestEngines.Home(api: _rig.Api, cli: _rig.Cli), _rig.Options, NullLogger<Gitberth.Deploy.OneOffRunner>.Instance);
        var jobs = new Gitberth.Deploy.CommandJobs(_rig.Db, runner, _rig.Home, _rig.Activity, notifier, NullLogger<Gitberth.Deploy.CommandJobs>.Instance, catalog, hostGuard: _guard);
        var release = new Gitberth.Deploy.ReleaseCommands(_rig.Db, runner, NullLogger<Gitberth.Deploy.ReleaseCommands>.Instance, catalog, hostGuard: _guard);
        var compose = new Gitberth.Compose.ComposeApps(_rig.Db, _rig.Apps, _rig.Actions, _rig.Protector, _rig.Home, _rig.Health, _rig.Stats, _rig.Options,
            NullLogger<Gitberth.Compose.ComposeApps>.Instance, hostGuard: _guard);
        var users = await PeopleAsync();
        var inline = place == "inline Compose file" ? await ComposeAppAsync("media", git: false) : 0;
        var gitCompose = place == "Git Compose file" ? await ComposeAppAsync("shop", git: true) : 0;
        int? command = null;
        if (place is "config file removed" or "scheduled command changed")
            using (Rights.Begin(Admin))
            {
                command = place == "config file removed"
                    ? (await configs.SaveAsync("portainer", null, new ConfigFileInput("/etc/app.yml", "a: 1\n", false, "644", null))).Id
                    : (await jobs.AddAsync("portainer", new Gitberth.Deploy.JobInput("Nightly", "0 3 * * *", "true", CommandPlace.Exec, null, 30))).CommandId;
                Assert.NotNull(command);
            }

        async Task<string?> Asked(Who who)
        {
            using var acting = Rights.Begin(who);
            return place switch
            {
                "terminal" => (await _terminals.IssueAsync("portainer", null, true, 120, 32, who.Name)).Problem,
                "config file added" => Refused((await configs.SaveAsync("portainer", null, new ConfigFileInput("/usr/local/bin/entry.sh", "#!/bin/sh\n", false, "755", null))).Message),
                "config file removed" => Refused((await configs.RemoveAsync(command!.Value)).Message),
                "scheduled command added" => Refused((await jobs.AddAsync("portainer", new Gitberth.Deploy.JobInput("Take over", "* * * * *", "docker ps", CommandPlace.Exec, null, 30))).Message),
                "scheduled command changed" => Refused((await jobs.ChangeAsync(command!.Value, new Gitberth.Deploy.JobInput("Nightly", "0 3 * * *", "docker ps", CommandPlace.Exec, null, 30))).Message),
                "release command" => Refused((await release.SaveAsync("portainer", "docker ps", null, null)).Message),
                "inline Compose file" => (await compose.SaveInlineAsync(inline, "services:\n  web:\n    image: docker:cli\n", "web")).Problem,
                "Git Compose file" => (await compose.SaveGitAsync(gitCompose, "compose.yaml", "web")).Problem,
                "New app's create" => AppCreator.HostRefusal("web", new ContainerSettings { Image = "docker:cli", Mounts = [new(MountKind.Bind, "/var/run/docker.sock", "/var/run/docker.sock")] }),
                _ => Gitberth.Deploy.DeployPipeline.AdminsOwn(new Deployment { Trigger = DeployTrigger.Created, RequestedBy = $"User|UI|10.1.1.5|{who.Name}" }, users)
                    ? null : "not the admin's own: the guard holds what it gives of the host",
            };
        }

        var refused = await Asked(Developer);
        Assert.True(refused is not null && (refused.Contains("access to the host", StringComparison.Ordinal) || refused.Contains("of the host", StringComparison.Ordinal)),
            $"{place}: {refused ?? "nothing was refused"}");
        Assert.Null(Refused(await Asked(Admin)));
    }

    // A message that's the host's refusal; null for any other (an Admin's save says what it saved).
    private static string? Refused(string? message) =>
        message is not null && (message.Contains("access to the host", StringComparison.Ordinal) || message.StartsWith("not the admin's own", StringComparison.Ordinal)) ? message : null;

    [Fact]
    public async Task New_app_refuses_a_developer_a_container_that_reaches_the_host()
    {
        var images = new ImageKit.Engine();
        var steps = new ImageKit.CreateSteps();
        using var db = new ImageKit.Db();
        images.Add(ImageKit.Image(ImageKit.Id('6'), ["nginx:1.27"], ["nginx@" + ImageKit.Digest('6')], exposed: ["80/tcp"]));
        var creator = new AppCreator(steps, ImageKit.Images(images, db), new GitberthOptions { DataDir = Path.GetTempPath(), Network = "gitberth" }, NullLogger<AppCreator>.Instance);
        var draft = await creator.DraftFromParsedAsync(DockerRunParser.Parse("docker run --name web -p 8080:80 -v /var/run/docker.sock:/var/run/docker.sock --privileged nginx:1.27"));

        using (Rights.Begin(Developer))
        {
            var plan = await creator.PlanAsync(draft);
            Assert.False(plan.CanCreate);
            Assert.Contains(plan.Problems, p => p.Message == $"{HostRefusal} This gives web the host folder /var/run/docker.sock; privileged mode.");
            Assert.Equal($"{HostRefusal} This gives web the host folder /var/run/docker.sock; privileged mode.",
                Assert.Throws<RightsException>(() => creator.Start(plan with { Problems = [] })).Message);
        }
        Assert.Empty(steps.Timeline);
        using (Rights.Begin(Admin))
            Assert.DoesNotContain((await creator.PlanAsync(draft)).Problems, p => p.Message.Contains("access to the host", StringComparison.Ordinal));
    }
}
