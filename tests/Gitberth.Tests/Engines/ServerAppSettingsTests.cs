using Gitberth.Apps;
using Gitberth.Components.Shared.Network;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.Engines;

/// <summary>
/// An app on a server behind its screens (M4b2): what a server carries of its settings and how New app's form and its
/// Settings say what it doesn't; New app makes one (a Git app with Runs on, an image app's row and first deploy); its
/// settings change by a deploy, never live, a change its next deploy would refuse is refused before it's saved, and what
/// its deploy would refuse is known before it's built; its own address stands for it in lists and Open; and a change that
/// applies while it runs reads whether it runs from its server.
/// </summary>
public sealed class ServerAppSettingsTests
{
    private const string Ip = "192.0.2.21";

    // The rig with the stand-in server Rack and Gitberth's app shop on it: its container 9001 (running, at Ip) with its
    // volume at /data, as its settings have it.
    private static async Task<(PageRig Page, int Id)> ShopAsync(Action<AppDefinition>? change = null, bool running = true)
    {
        var page = new PageRig();
        await page.Rig.AddServerAsync();
        var install = await InstallIds.GetAsync(page.Rig.Db);
        var shop = new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222",
            ProtectedAgentKey = page.Rig.Protector.Protect(AgentStandIn.Key),
        };
        shop.Ports.Add(new PortMapping { ContainerPort = 8080, Access = PortAccess.Internal, IsWeb = true });
        shop.Volumes.Add(new VolumeMount { Source = "data", Target = "/data" });
        change?.Invoke(shop);
        var id = await page.Rig.AddAsync(shop);
        var guest = page.Rig.Proxmox.App(9001, "gb-shop", running, notes: ServerAgents.Notes(id, "shop", install));
        guest.Config["mp0"] = "local-lvm:vm-9001-disk-1,mp=/data,size=8G";
        guest.Address = Ip;
        return (page, id);
    }

    // ---- What a server carries ----

    [Fact]
    public void A_server_takes_its_settings_without_a_log_driver_or_an_init_and_names_what_it_cant_carry_by_its_field()
    {
        var settings = new ContainerSettings
        {
            Image = "nginx:1.29-alpine", Logging = new LogSetting("json-file", new Dictionary<string, string> { ["max-size"] = "10m" }), Init = true,
            Mounts = [new MountSetting(MountKind.Volume, "gb-x-data", "/data"), new MountSetting(MountKind.Bind, "/srv/x", "/x"), new MountSetting(MountKind.Tmpfs, "", "/tmp")],
            ExtraHosts = ["printer.lan:192.0.2.9"], ShmSizeBytes = 128L << 20, Privileged = true, NetworkMode = "host",
        };
        var forServer = ServerRules.ForServer(settings);
        Assert.Equal(("", false), (forServer.Logging.Driver, forServer.Init));
        Assert.Equal("unless-stopped", forServer.Restart.Name);
        Assert.Equal(
        [
            (SettingField.Mounts, "a folder of this host (/srv/x) mounted at /x"), (SettingField.Mounts, "tmpfs mounts"), (SettingField.NetworkMode, "a network mode of its own"),
            (SettingField.ExtraHosts, "extra hosts"), (SettingField.ShmSize, "a shared memory size"), (SettingField.Capabilities, "security settings"),
        ], ServerRules.NotCarried(forServer));
        Assert.Empty(ServerRules.NotCarried(new ContainerSettings { Image = "nginx:1.29-alpine", Mounts = [new MountSetting(MountKind.Volume, "gb-x-data", "/data", ReadOnly: true)] }));
        Assert.Equal("restart retries", ServerRules.NotCarried(new ContainerSettings { Restart = new RestartSetting("on-failure", 3) }).Single().What);
        Assert.Equal("tmpfs mounts and extra hosts", ServerRules.Join(["tmpfs mounts", "extra hosts"]));
        Assert.Equal("a, b and c", ServerRules.Join(["a", "b", "c"]));
    }

    [Fact]
    public void A_volume_change_that_would_leave_data_behind_on_the_server_is_named_and_one_that_wouldnt_isnt()
    {
        IReadOnlyList<ServerVolume> current = [new("mp0", "local-lvm:vm-9001-disk-1", "/data", false)];
        Assert.Null(ServerRules.VolumesChange("Rack", current, [new(MountKind.Volume, "gb-shop-data", "/data/")]));
        Assert.Null(ServerRules.VolumesChange("Rack", current, [new(MountKind.Volume, "gb-shop-data", "/data"), new(MountKind.Volume, "gb-shop-cache", "/cache")]));
        Assert.Equal("Its data at /data is in a volume on Rack, which Gitberth can't move to another path or let go of there yet: keep a volume at /data, or its next deploy is refused.",
            ServerRules.VolumesChange("Rack", current, [new(MountKind.Volume, "gb-shop-data", "/srv/data")]));
        Assert.Equal("The volume at /data is writable on Rack, and Gitberth can't change that there yet: set it back, or its next deploy is refused.",
            ServerRules.VolumesChange("Rack", current, [new(MountKind.Volume, "gb-shop-data", "/data", ReadOnly: true)]));
        // A folder of this host at its path isn't its volume there.
        Assert.NotNull(ServerRules.VolumesChange("Rack", current, [new(MountKind.Bind, "/srv/shop", "/data")]));
    }

    [Fact]
    public void An_app_on_a_server_stands_for_its_own_address_its_web_port_first_and_opened_only_while_it_runs()
    {
        var app = new AppDefinition { Id = 7, Name = "Shop", Slug = "shop", EngineId = "pve-1" };
        app.Ports.Add(new PortMapping { Id = 1, ContainerPort = 9090, Access = PortAccess.Internal });
        app.Ports.Add(new PortMapping { Id = 2, ContainerPort = 8080, Access = PortAccess.Internal, IsWeb = true });
        app.Ports.Add(new PortMapping { Id = 3, ContainerPort = 5432, Access = PortAccess.Internal });
        var running = new NetworkContainer("c1", "gb-shop", "gitberth/shop:2", "", "running", "Up 1 hour", "/.gitberth/gitberth-agent", new Dictionary<string, string>(), [], null,
            [new NetworkEndpoint("eth0", Ip, null, [], [], 0)]);

        Assert.Equal($"http://{Ip}:8080", AddressBook.Primary(AddressBook.ForServerApp(app, running, domainsOn: false)));
        // A host app's own LAN address (macvlan) never stands for it: its LAN port's does, as before.
        var here = AddressBook.ForServerApp(app, running, domainsOn: false) with { OnServer = false };
        Assert.Null(AddressBook.Primary(here));

        var chips = AddressBook.ForServerAppContainer(app, running).Chips;
        Assert.Equal(["8080", "9090", "5432"], chips.Select(c => c.Label));
        Assert.Equal((AddressChipKind.Open, $"http://{Ip}:8080"), (chips[0].Kind, chips[0].Value));
        Assert.Equal((AddressChipKind.Copy, $"{Ip}:5432"), (chips[2].Kind, chips[2].Value));
        var stopped = AddressBook.ForServerAppContainer(app, running with { State = "exited", Status = "Exited (0)" });
        Assert.All(stopped.Chips, c => Assert.Equal(AddressChipKind.Copy, c.Kind));
        Assert.Contains("stopped", stopped.Chips[0].Tooltip);
        // No ports: its address alone; no container there: nothing.
        var worker = new AppDefinition { Id = 8, Name = "Worker", Slug = "worker", EngineId = "pve-1" };
        Assert.Equal([(Ip, 0)], AddressBook.ForServerAppContainer(worker, running).Chips.Select(c => (c.Label, c.ContainerPort)));
        Assert.Empty(AddressBook.ForServerAppContainer(app, null).Chips);
    }

    [Fact]
    public void A_server_apps_ports_need_no_host_port_only_a_port_of_their_own_once()
    {
        var draft = ContainerPortsDraft.ForNew([new PortRule(8080, "tcp", PortAccess.Lan)], 8080);
        draft.Rows.Add(draft.NewRow());
        draft.Rows[^1].ContainerPort = 8080;
        draft.Rows.Add(draft.NewRow());
        Assert.Contains(draft.Problems(), p => p.Field == PortField.HostPort);
        Assert.Equal([(1, "8080/tcp is listed twice."), (2, "Each port needs a container port between 1 and 65535.")],
            draft.ServerProblems().Select(p => (p.Row!.Value, p.Message)));
    }

    // ---- New app ----

    [Fact]
    public async Task New_apps_plan_for_a_server_names_what_it_cant_carry_and_asks_nothing_of_this_hosts_ports()
    {
        await using var page = new PageRig();
        await page.Rig.AddServerAsync();
        var creator = page.Services.GetRequiredService<AppCreator>();
        NewAppDraft Draft(ContainerSettings settings, int? registry = null, IReadOnlyList<NetworkJoin>? networks = null) => new()
        {
            Source = AppSource.Registry, Name = "Notes", Settings = settings, EngineId = "pve-1", RegistryId = registry, ExtraNetworks = networks ?? [],
            Options = new AppOptions { Name = "Notes", WebPort = 80 },
        };
        // Its ports at its own address there: a host port taken on this host means nothing (3000 is orb's).
        var plan = await creator.PlanAsync(Draft(new ContainerSettings { Image = "nginx:1.29-alpine", Ports = [new PortRule(80, "tcp", PortAccess.Lan, 3000)] }));
        Assert.True(plan.CanCreate, string.Join(" ", plan.Problems.Select(p => p.Message)));
        Assert.Equal(("notes", "gb-notes", ""), (plan.Slug, plan.Container, plan.DockerRun));
        Assert.Equal([new PortRule(80, "tcp", PortAccess.Internal)], plan.Settings.Ports);
        Assert.Contains("It answers on port 80 at its own address on your LAN.", plan.Consequence);
        Assert.Contains("the image is pulled on this host, gets Gitberth's agent and is shipped.", plan.Consequence);
        Assert.Empty(page.Rig.Created);
        // A local image is shipped as this host has it, as its deploy takes it; the form's tag says which.
        var local = await creator.PlanAsync(Draft(new ContainerSettings { Image = "nginx:1.29-alpine" }) with { Source = AppSource.Local });
        Assert.Contains("the image on this host gets Gitberth's agent and is shipped.", local.Consequence);
        Assert.Equal(
            ["On this host, shipped to Rack", "On this host, shipped to Rack", "Pulled here, shipped to Rack", "Pulled here, shipped to Rack"],
            new[] { (AppSource.Local, false), (AppSource.Manual, true), (AppSource.Manual, false), (AppSource.Registry, true) }
                .Select(x => Gitberth.Components.NewApp.NewAppText.ShippedTo(x.Item1, x.Item2, "Rack")));

        var refused = await creator.PlanAsync(Draft(new ContainerSettings
        {
            Image = "nginx:1.29-alpine", Mounts = [new MountSetting(MountKind.Bind, "/srv/notes", "/data")], Logging = new LogSetting("json-file"),
        }, registry: 4, networks: [new NetworkJoin("backend", [])]));
        Assert.False(refused.CanCreate);
        // A registry Gitberth signs in to reaches a server (M6a1): its deploys pull the image here with the saved login.
        Assert.Equal(
        [
            "A server can't run a folder of this host (/srv/notes) mounted at /data yet: take it out, or keep it on this host.",
            "On a server it has no networks of its own: it gets its own address on your LAN. Take the networks out.",
        ], refused.Problems.Select(p => p.Message));

        // A create's job never makes a server's app on this host.
        var job = creator.Start(plan);
        Assert.False((await job.Completion).Ok);
        Assert.Empty(page.Rig.Created);
    }

    [Fact]
    public async Task An_image_app_on_a_server_is_saved_in_its_rows_and_left_for_its_first_deploy()
    {
        await using var page = new PageRig();
        await page.Rig.AddServerAsync();
        var plan = await page.Services.GetRequiredService<AppCreator>().PlanAsync(new NewAppDraft
        {
            Source = AppSource.Registry, Name = "Notes", EngineId = "pve-1",
            Settings = new ContainerSettings
            {
                Image = "nginx:1.29-alpine", Ports = [new PortRule(80, "tcp", PortAccess.Lan, 8081), new PortRule(9000, "tcp", PortAccess.Internal)],
                Mounts = [new MountSetting(MountKind.Volume, "gb-notes-data", "/data")], Logging = new LogSetting("json-file"), Command = ["nginx", "-g", "daemon off;"],
                Env = [new EnvSetting("PATH", "/usr/bin", FromImage: true), new EnvSetting("GREETING", "hello"), new EnvSetting("API_TOKEN", "s3cret", Secret: true)],
                Resources = new ResourceSetting(MemoryBytes: 256L << 20, Cpus: 0.5), StopTimeoutSeconds = 20,
            },
            Options = new AppOptions { Name = "Notes", WebPort = 80, HealthCheckPath = "/health", SecretKeys = ["API_TOKEN"] },
        });
        Assert.True(plan.CanCreate, string.Join(" ", plan.Problems.Select(p => p.Message)));

        var id = await page.Rig.Apps.CreateOnServerAsync(plan);

        await using var db = page.Rig.Db.CreateDbContext();
        var row = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.EnvVars).Include(a => a.Volumes).AsSplitQuery().SingleAsync(a => a.Id == id);
        Assert.Equal(("Notes", "notes", AppSource.Registry, "pve-1", "nginx:1.29-alpine"), (row.Name, row.Slug, row.Source, row.EngineId, row.ImageRef));
        Assert.True(row.Deployed);
        Assert.Null(row.CurrentImage);
        Assert.Equal(UpdatePolicy.Off, row.UpdatePolicy);
        Assert.Equal("/health", row.HealthCheckPath);
        Assert.Equal([(80, PortAccess.Internal, (int?)null, true), (9000, PortAccess.Internal, null, false)],
            row.Ports.OrderBy(p => p.Id).Select(p => (p.ContainerPort, p.Access, p.HostPort, p.IsWeb)));
        Assert.Equal([("data", "/data")], row.Volumes.Select(v => (v.Source, v.Target)));
        Assert.Equal(["API_TOKEN", "GREETING"], row.EnvVars.Select(v => v.Key).Order(StringComparer.Ordinal));
        Assert.True(row.EnvVars.Single(v => v.Key == "API_TOKEN").IsSecret);
        Assert.Equal((256, 0.5), (row.MemoryLimitMb, row.CpuLimit));
        var extras = GitExtras.Parse(row.RuntimeExtras)!;
        Assert.Equal(["nginx", "-g", "daemon off;"], extras.Command!);
        Assert.Equal((20, (string?)null), (extras.StopTimeout, extras.LogDriver));
        // What the Settings tab shows of it: its image, which it may change.
        Assert.Equal("nginx:1.29-alpine", GitAppSettings.ToContainer(row, page.Rig.Protector).Image);
        Assert.DoesNotContain(SettingField.Image, GitAppSettings.ReadOnlyFor(row));
        // Made again with the plan of a name taken meanwhile: said, not made under another name.
        Assert.Contains("was taken meanwhile", (await Assert.ThrowsAsync<InvalidOperationException>(() => page.Rig.Apps.CreateOnServerAsync(plan))).Message);
    }

    [Fact]
    public async Task A_git_app_with_runs_on_is_made_on_its_server_and_one_it_cant_carry_isnt()
    {
        await using var page = new PageRig();
        await page.Rig.AddServerAsync();
        var apps = page.Rig.Apps;
        var model = new AppSettingsModel { Name = "Blog", EngineId = "pve-1", Ports = [new PortRow { ContainerPort = 3000, Access = PortAccess.Internal, IsWeb = true }] };
        Assert.Empty(await apps.ValidateAsync(null, model));
        var id = await apps.CreateAsync(new GitHubRepoRef("acme", "blog"), model, null);
        Assert.Equal("pve-1", (await page.Rig.RowAsync(a => a.Id == id))!.EngineId);

        var compose = new AppSettingsModel { Name = "Stack", EngineId = "pve-1", ComposeFile = "compose.yaml", WebService = "web", Volumes = [new VolumeRow { Source = "/srv/stack", Target = "/data" }] };
        Assert.Equal([AppService.ComposeOnServer, "/srv/stack is a folder of this host, which a server can't mount: give it a volume of its own."],
            (await apps.ValidateAsync(null, compose)).TakeLast(2));
        var gone = new AppSettingsModel { Name = "Gone", EngineId = "pve-9" };
        Assert.Contains("That server isn't in Settings › Engines any more: pick where it runs again.", await apps.ValidateAsync(null, gone));
        await Assert.ThrowsAsync<InvalidOperationException>(() => apps.CreateAsync(new GitHubRepoRef("acme", "gone"), gone, null));
        Assert.Null(await page.Rig.RowAsync(a => a.Name == "Gone"));
    }

    [Fact]
    public async Task A_new_apps_limits_and_restart_policy_its_server_cant_run_are_refused_before_its_made()
    {
        await using var page = new PageRig();
        await page.Rig.AddServerAsync();
        AppSettingsModel Model(ContainerSettings limits, string restart = "unless-stopped") => new()
        {
            Name = "Shop", EngineId = "pve-1", RestartPolicy = restart, Limits = limits,
            MemoryLimitMb = GitAppSettings.MemoryMb(limits.Resources.MemoryBytes), CpuLimit = limits.Resources.Cpus,
        };
        // Its memory and CPUs: what a server takes.
        Assert.Empty(await page.Rig.Apps.ValidateAsync(null, Model(new ContainerSettings { Resources = new ResourceSetting(MemoryBytes: 256L << 20, Cpus: 1) })));
        // A CPU priority, a process limit and shared memory (New app's Resources, set before the server was picked): refused
        // in the words its deploy would use, before anything is made. So is a restart policy it doesn't have there.
        var limits = new ContainerSettings { Resources = new ResourceSetting(MemoryBytes: 256L << 20, Cpus: 1, CpuShares: 512, PidsLimit: 200), ShmSizeBytes = 256L << 20 };
        Assert.Equal(["A server can't run CPU shares or pinned CPUs, a process limit and a shared memory size yet: take them out, or keep it on this host."],
            await page.Rig.Apps.ValidateAsync(null, Model(limits)));
        Assert.Equal(["A server can't run restart retries yet: take it out, or keep it on this host."],
            await page.Rig.Apps.ValidateAsync(null, Model(new ContainerSettings(), "on-failure")));
        // On this host it has them all.
        var here = Model(limits, "on-failure");
        here.EngineId = null;
        Assert.Empty(await page.Rig.Apps.ValidateAsync(null, here));
    }

    [Fact]
    public async Task A_variable_its_server_cant_keep_is_named_before_its_made_and_its_value_is_never_said()
    {
        await using var page = new PageRig();
        await page.Rig.AddServerAsync();
        // A Git app (New app's Git repository or upload): checked with its settings.
        var git = new AppSettingsModel { Name = "Shop", EngineId = "pve-1", Env = [new EnvRow { Key = "SITE_NAME", Value = "Café" }, new EnvRow { Key = "GREETING", Value = "hello there" }] };
        Assert.Equal(["The variable SITE_NAME can't go to Rack as it is: its value has a character outside ASCII, which Proxmox doesn't keep as it is. Change it, or keep it on this host."],
            await page.Rig.Apps.ValidateAsync(null, git));
        git.EngineId = null;
        Assert.Empty(await page.Rig.Apps.ValidateAsync(null, git));

        // An image app (Configure's plan): its own variables and the image's, each by its name.
        var plan = await page.Services.GetRequiredService<AppCreator>().PlanAsync(new NewAppDraft
        {
            Source = AppSource.Registry, Name = "Notes", EngineId = "pve-1",
            Settings = new ContainerSettings
            {
                Image = "nginx:1.29-alpine",
                Env = [new EnvSetting("TLS_KEY", "-----BEGIN KEY-----\nAAAA\n-----END KEY-----"), new EnvSetting("MOTTO", "ends here ", FromImage: true), new EnvSetting("GREETING", "hello")],
            },
            Options = new AppOptions { Name = "Notes" },
        });
        Assert.False(plan.CanCreate);
        Assert.Equal(
        [
            (SettingField.Env, "The variable TLS_KEY can't go to Rack as it is: its value has a line break or another control character, which Proxmox refuses. Change it, or keep it on this host."),
            (SettingField.Env, "The variable MOTTO, which the image sets, can't go to Rack as it is: its value ends with a space or a tab, which Proxmox drops. Give it a value of its own, or keep it on this host."),
        ], plan.Problems.Select(p => (p.Field, p.Message)));
        Assert.DoesNotContain(plan.Problems, p => p.Message.Contains("BEGIN", StringComparison.Ordinal) || p.Message.Contains("ends here", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_server_before_proxmox_ve_9_1_isnt_taken_for_a_new_app()
    {
        await using var page = new PageRig();
        page.Rig.Proxmox.Version = "8.4.1";
        await page.Rig.AddServerAsync();
        var model = new AppSettingsModel { Name = "Blog", EngineId = "pve-1" };

        Assert.Equal(["Rack runs Proxmox VE 8.4.1, and Gitberth's apps need Proxmox VE 9.1 or later: pick another server, or this host."],
            await page.Rig.Apps.ValidateAsync(null, model));
        await Assert.ThrowsAsync<InvalidOperationException>(() => page.Rig.Apps.CreateAsync(new GitHubRepoRef("acme", "blog"), model, null));
        Assert.Null(await page.Rig.RowAsync(a => a.Name == "Blog"));
    }

    // ---- Its settings ----

    [Fact]
    public async Task Its_settings_load_as_a_deployed_apps_with_its_server_and_the_volumes_of_its_container_there()
    {
        var (page, _) = await ShopAsync();
        await using var _ = page;
        var settings = (await page.Services.GetRequiredService<AppSettingsService>().LoadAsync("gb-shop"))!;
        Assert.True(settings.Access.ViaDeploy);
        Assert.Equal("Rack", settings.Server);
        Assert.Equal([("/data", false)], settings.ServerVolumes!.Select(v => (v.Path, v.ReadOnly)));
        Assert.Contains(SettingField.Image, settings.Access.ReadOnly);
    }

    [Fact]
    public async Task A_change_of_its_memory_waits_for_a_deploy_which_apply_starts_while_it_runs_there()
    {
        var (page, id) = await ShopAsync();
        await using var _ = page;
        var service = page.Services.GetRequiredService<AppSettingsService>();
        var settings = (await service.LoadAsync("gb-shop"))!;
        var wanted = settings.Container with { Resources = settings.Container.Resources with { MemoryBytes = 512L << 20 } };
        var plan = await service.PlanAsync("gb-shop", new SettingsEdit(settings.ContainerId, settings.Container, wanted, settings.Options, settings.Options));

        Assert.Empty(plan.Problems);
        Assert.All(plan.Lines.Where(l => l.Field is not null), l => Assert.Equal(ApplyKind.Deploy, l.How));
        Assert.Equal("Applies with a deploy without a build: a few seconds offline while its container on Rack is replaced.", plan.Consequence);
        var before = page.Rig.Engine.Writes.Count;

        var outcome = await service.ApplyAsync(plan);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal("Saved. A deploy without a build applies it.", outcome.Message);
        Assert.NotNull(outcome.DeploymentId);
        var row = (await page.Rig.RowAsync(a => a.Id == id))!;
        Assert.Equal((512, true), (row.MemoryLimitMb, row.ConfigChangePending));
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.Equal(DeployTrigger.ConfigChange, (await db.Deployments.SingleAsync(d => d.Id == outcome.DeploymentId)).Trigger);
        // Nothing of this host's Docker was asked to change a container (no docker update).
        Assert.Equal(before, page.Rig.Engine.Writes.Count);
    }

    [Fact]
    public async Task A_change_its_server_cant_run_or_its_next_deploy_would_refuse_is_refused_before_its_saved()
    {
        var (page, _) = await ShopAsync();
        await using var _ = page;
        var service = page.Services.GetRequiredService<AppSettingsService>();
        var settings = (await service.LoadAsync("gb-shop"))!;
        Task<SettingsPlan> PlanAsync(ContainerSettings wanted) =>
            service.PlanAsync("gb-shop", new SettingsEdit(settings.ContainerId, settings.Container, wanted, settings.Options, settings.Options));

        var tmpfs = await PlanAsync(settings.Container with { Mounts = [.. settings.Container.Mounts, new MountSetting(MountKind.Tmpfs, "", "/tmp")] });
        Assert.Equal("Rack can't run tmpfs mounts yet: take it out, or its next deploy is refused.", tmpfs.Problems.Single().Message);
        Assert.False(tmpfs.CanApply);

        var moved = await PlanAsync(settings.Container with { Mounts = [new MountSetting(MountKind.Volume, "gb-shop-data", "/srv/data")] });
        Assert.Equal("Its data at /data is in a volume on Rack, which Gitberth can't move to another path or let go of there yet: keep a volume at /data, or its next deploy is refused.",
            moved.Problems.Single().Message);
        var outcome = await service.ApplyAsync(moved);
        Assert.False(outcome.Ok);
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.Equal(["/data"], await db.Volumes.Where(v => v.AppId == settings.App.AppId).Select(v => v.Target).ToListAsync());
    }

    [Fact]
    public async Task A_variable_its_server_cant_keep_is_refused_before_its_saved_and_said_before_a_deploy()
    {
        var (page, id) = await ShopAsync();
        await using var _ = page;
        var service = page.Services.GetRequiredService<AppSettingsService>();
        var settings = (await service.LoadAsync("gb-shop"))!;
        Task<SettingsPlan> PlanAsync(params EnvSetting[] added) => service.PlanAsync("gb-shop",
            new SettingsEdit(settings.ContainerId, settings.Container, settings.Container with { Env = [.. settings.Container.Env, .. added] }, settings.Options, settings.Options));

        var plan = await PlanAsync(new EnvSetting("SITE_NAME", "Café"));
        Assert.Equal((SettingField.Env, "The variable SITE_NAME can't go to Rack as it is: its value has a character outside ASCII, which Proxmox doesn't keep as it is. Change it, or its next deploy is refused."),
            (plan.Problems.Single().Field, plan.Problems.Single().Message));
        Assert.False(plan.CanApply);
        Assert.False((await service.ApplyAsync(plan)).Ok);
        // A value for previews only never goes to a server.
        Assert.Empty((await PlanAsync(new EnvSetting("SITE_NAME", "Café", Scope: EnvScope.Preview))).Problems);

        // One saved another way (an agent's tool, the API): said before a deploy, by its name, as the deploy refuses it.
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            db.EnvVars.Add(new EnvVar { AppId = id, Key = "MOTTO", ProtectedValue = page.Rig.Protector.Protect("ends here ") });
            await db.SaveChangesAsync();
        }
        Assert.Equal("The variable MOTTO can't go to Rack as it is: its value ends with a space or a tab, which Proxmox drops. Change it in its Environment tab.",
            await page.Rig.Pipeline.WhyNotOnServerAsync(id));
    }

    [Fact]
    public async Task An_image_app_on_a_server_changes_its_image_with_a_deploy_that_pulls_it()
    {
        var (page, id) = await ShopAsync(shop => (shop.Source, shop.ImageRef, shop.CurrentImage, shop.Owner, shop.Repo) = (AppSource.Registry, "nginx:1.29-alpine", "nginx:1.29-alpine", "", ""));
        await using var _ = page;
        var service = page.Services.GetRequiredService<AppSettingsService>();
        var settings = (await service.LoadAsync("gb-shop"))!;
        Assert.Equal("nginx:1.29-alpine", settings.Container.Image);
        Assert.DoesNotContain(SettingField.Image, settings.Access.ReadOnly);

        var plan = await service.PlanAsync("gb-shop", new SettingsEdit(settings.ContainerId, settings.Container, settings.Container with { Image = "nginx:1.30-alpine" },
            settings.Options, settings.Options));
        Assert.Equal(ApplyKind.Rebuild, plan.Lines.Single(l => l.Field == SettingField.Image).How);
        Assert.Equal("Applies with a deploy that pulls the new image: a few seconds offline while its container on Rack is replaced.", plan.Consequence);

        var outcome = await service.ApplyAsync(plan);
        Assert.Equal("Saved. A deploy pulls the new image and applies it.", outcome.Message);
        var row = (await page.Rig.RowAsync(a => a.Id == id))!;
        Assert.Equal(("nginx:1.30-alpine", true), (row.ImageRef, row.RebuildPending));
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.Equal(DeployTrigger.ConfigChange, (await db.Deployments.SingleAsync(d => d.Id == outcome.DeploymentId)).Trigger);
    }

    // ---- What its deploy would refuse, before it's built ----

    [Fact]
    public async Task What_its_server_would_refuse_is_known_before_a_deploy_and_nothing_is_for_an_app_it_can_run()
    {
        var (page, id) = await ShopAsync();
        await using var _ = page;
        var pipeline = page.Rig.Pipeline;
        Assert.Null(await pipeline.WhyNotOnServerAsync(id));
        Assert.Null(await pipeline.WhyNotOnServerAsync(page.Rig.OrbId));

        // A release command reaches a server (M6a1), and so do previews (M6c).
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.ReleaseCommand, "./migrate"));
        Assert.Null(await pipeline.WhyNotOnServerAsync(id));
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.PreviewMode, PreviewMode.PullRequests));
        Assert.Null(await pipeline.WhyNotOnServerAsync(id));

        // Its settings saved elsewhere (an agent's tool) moved its volume: the move its deploy would refuse.
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.PreviewMode, PreviewMode.Off));
            await db.Volumes.Where(v => v.AppId == id).ExecuteUpdateAsync(s => s.SetProperty(v => v.Target, "/srv/data"));
        }
        Assert.StartsWith("shop's container 9001 on Rack has a volume at /data, which the app's settings don't have any more", await pipeline.WhyNotOnServerAsync(id));
    }

    [Fact]
    public async Task A_change_applied_while_it_runs_asks_its_server_whether_it_runs_never_this_hosts_docker()
    {
        var (running, id) = await ShopAsync();
        await using (running)
        {
            await using (var db = running.Rig.Db.CreateDbContext())
                await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.ConfigChangePending, true));
            Assert.NotNull(await running.Rig.Actions.ApplyIfRunningAsync(id));
        }
        var (stopped, stoppedId) = await ShopAsync(running: false);
        await using (stopped)
            Assert.Null(await stopped.Rig.Actions.ApplyIfRunningAsync(stoppedId));
    }
}
