using Gitberth.Apps;
using Gitberth.Network;
using Gitberth.Sources;

namespace Gitberth.Tests;

/// <summary>
/// The rest of what a pasted Compose service or docker run command can say: every key or option Gitberth drops with its
/// reason, each form it refuses with an error, and the shell words a paste can trip over (an open quote, a variable
/// without a name, a command substitution inside quotes).
/// </summary>
public class PasteLeftoversTests
{
    private static ParsedApp Service(string body) => ComposeParser.Parse("services:\n  app:\n" + string.Join('\n', body.Replace("\r\n", "\n").Split('\n').Select(l => "    " + l)));

    private static ParsedApp Run(string args) => DockerRunParser.Parse("docker run " + args);

    private static List<string> Texts(ParsedApp app, ParseSeverity severity) => app.Issues.Where(i => i.Severity == severity).Select(i => i.Text).ToList();

    [Fact]
    public void A_compose_paste_that_isnt_a_service_says_what_it_is_instead()
    {
        // An empty services: block, a services: that holds a word, a mapping with nothing like a service in it.
        Assert.Equal(["There's no service in the paste."], Texts(ComposeParser.Parse("services: {}\n"), ParseSeverity.Error));
        Assert.Equal(["services: should hold the services, each under its name."], Texts(ComposeParser.Parse("services: web\n"), ParseSeverity.Error));
        Assert.Equal(["That isn't a Compose service: a service has an image: (and ports:, environment: and the like)."],
            Texts(ComposeParser.Parse("colour: blue\nsize: 3\n"), ParseSeverity.Error));
        Assert.Empty(ComposeParser.Read("colour: blue\n").Services);
    }

    [Fact]
    public void A_variable_left_open_is_an_error_and_the_text_stops_there()
    {
        var app = Service("image: nginx:1.27\nenvironment:\n  URL: http://${HOST:-x/path");

        Assert.Contains("${HOST:-x/path isn't closed: add the } that ends it.", Texts(app, ParseSeverity.Error));
        Assert.Equal("http://", app.Settings.Env.Single(e => e.Key == "URL").Value);
    }

    [Fact]
    public void Every_compose_key_gitberth_doesnt_keep_is_dropped_with_its_reason()
    {
        var app = Service("""
            image: nginx:1.27
            label_file: ./labels
            runtime: runc
            cgroup_parent: m-executor
            isolation: process
            cpu_count: 2
            blkio_config:
              weight: 300
            cpu_rt_period: 1400us
            device_cgroup_rules:
              - 'c 1:3 mr'
            storage_opt:
              size: 1G
            annotations:
              com.example.foo: bar
            attach: false
            develop:
              watch: []
            post_start:
              - command: echo hi
            use_api_socket: true
            provider:
              type: model
            pull_refresh_after: daily
            """);

        var dropped = Texts(app, ParseSeverity.Dropped);
        Assert.Equal(
        [
            "Not carried over: label_file: the file is on another machine: paste its labels under labels.",
            "Not carried over: runtime: it runs with Docker's default runtime.",
            "Not carried over: cgroup_parent: it runs in Docker's own cgroup.",
            "Not carried over: isolation is a Windows containers setting.",
            "Not carried over: cpu_count is a Windows containers setting.",
            "Not carried over: blkio_config: Gitberth doesn't keep disk I/O limits.",
            "Not carried over: cpu_rt_period: Gitberth doesn't keep real-time CPU or memory node settings.",
            "Not carried over: device_cgroup_rules: add the devices themselves under devices.",
            "Not carried over: storage_opt: Gitberth doesn't keep storage driver options.",
            "Not carried over: annotations: use labels instead.",
            "Not carried over: attach: its output is on the Logs tab.",
            "Not carried over: develop: Compose's file watching is for development on your own machine.",
            "Not carried over: post_start: Gitberth doesn't run commands in the container when it starts or stops.",
            "Not carried over: use_api_socket: mount /var/run/docker.sock under volumes if it needs Docker's API.",
            "Not carried over: provider: Compose's provider aren't containers Gitberth makes.",
            "Not carried over: pull_refresh_after: Gitberth checks for updates itself (Updates).",
        ], dropped);
        Assert.True(app.Ok);
    }

    [Fact]
    public void A_compose_service_with_an_image_name_docker_wont_take_and_a_lan_network_without_an_address()
    {
        var app = Service("image: \"Nginx Latest\"\nnetworks:\n  - gitberth-lan\n");

        Assert.Contains(Texts(app, ParseSeverity.Error), e => e.Contains("Nginx Latest", StringComparison.Ordinal));
        Assert.Contains("Not carried over: gitberth-lan without ipv4_address: give it its own LAN address on its LAN address card once it's created.", Texts(app, ParseSeverity.Dropped));
        Assert.Empty(app.Networks);
        Assert.Null(app.LanAddress);
    }

    [Fact]
    public void Long_form_ports_and_volumes_say_what_they_dont_keep()
    {
        var app = Service("""
            image: nginx:1.27
            ports:
              - target: 80
                published: 8080
                name: web
                app_protocol: http
            volumes:
              - type: volume
                source: data
                target: /data
                consistency: cached
              - type: tmpfs
                target: /run
                tmpfs:
                  size: 64m
                  mode: 1777
              - type: image
                source: alpine
                target: /img
                image:
                  subpath: /etc
              - type: volume
                target: /cache
                colour: blue
              - type: bind
                source: shared-data
                target: /shared
              - type: npipe
                source: \\.\pipe\docker_engine
                target: /pipe
            """);

        var dropped = Texts(app, ParseSeverity.Dropped);
        Assert.Contains("Not carried over: ports: name: web is only a description, which Docker doesn't keep.", dropped);
        Assert.Contains("Not carried over: ports: app_protocol: http is only a description, which Docker doesn't keep.", dropped);
        Assert.Contains("Not carried over: volumes: consistency: cached is a Docker Desktop setting, with no effect on Linux.", dropped);
        Assert.Contains("Not carried over: volumes: tmpfs: mode: the tmpfs gets Docker's defaults.", dropped);
        Assert.Contains("Not carried over: volumes: image: an image mount isn't kept.", dropped);
        Assert.Contains("Not carried over: volumes: type: image isn't kept: Gitberth keeps volumes, bind mounts and tmpfs.", dropped);
        Assert.Contains("Not carried over: volumes: type: npipe isn't kept: Gitberth keeps volumes, bind mounts and tmpfs.", dropped);
        var errors = Texts(app, ParseSeverity.Error);
        Assert.Contains("volumes: colour isn't a volume setting (type, source, target, read_only).", errors);
        Assert.Contains("volumes: a bind's source is an absolute path on the host, not shared-data.", errors);
        // What it does keep: the port, the tmpfs with its size, the anonymous volume.
        Assert.Equal([new PortRule(80, "tcp", PortAccess.Lan, 8080)], app.Settings.Ports);
        Assert.Contains(new MountSetting(MountKind.Tmpfs, "", "/run", false, 64L << 20), app.Settings.Mounts);
    }

    [Fact]
    public void Network_settings_gitberth_doesnt_keep_and_addresses_that_arent_ipv4()
    {
        var app = Service("""
            image: nginx:1.27
            networks:
              backend:
                ipv6_address: 2001:db8::10
                link_local_ips: [169.254.8.8]
                mac_address: 02:42:ac:11:65:43
                priority: 100
                gw_priority: 1
                driver_opts:
                  foo: bar
                colour: blue
              front:
                ipv4_address: 2001:db8::20
            """);

        var dropped = Texts(app, ParseSeverity.Dropped);
        Assert.Contains("Not carried over: networks: backend: ipv6_address: Docker gives it its addresses.", dropped);
        Assert.Contains("Not carried over: networks: backend: link_local_ips: Docker gives it its addresses.", dropped);
        Assert.Contains("Not carried over: networks: backend: mac_address: Docker gives it a MAC address of its own.", dropped);
        Assert.Contains("Not carried over: networks: backend: driver_opts aren't kept.", dropped);
        var notes = Texts(app, ParseSeverity.Note);
        Assert.Contains("networks: backend: priority: Gitberth's shared network carries its published ports and its way out.", notes);
        Assert.Contains("networks: backend: gw_priority: Gitberth's shared network carries its published ports and its way out.", notes);
        var errors = Texts(app, ParseSeverity.Error);
        Assert.Contains("networks: backend: colour isn't a network setting (aliases, ipv4_address).", errors);
        Assert.Contains("networks: front: ipv4_address 2001:db8::20 isn't an IPv4 address.", errors);
        Assert.Equal([("backend", (string?)null), ("front", null)], app.Networks.Select(n => (n.Name, n.IPv4Address)));
    }

    [Fact]
    public void Network_modes_extra_hosts_and_ulimits_it_cant_read()
    {
        var bridge = Service("image: nginx:1.27\nnetwork_mode: bridge");
        Assert.Contains("network_mode: bridge: Gitberth puts it on its shared network, where other containers reach it by name.", Texts(bridge, ParseSeverity.Note));
        Assert.Equal("", bridge.Settings.NetworkMode);

        var odd = Service("image: nginx:1.27\nnetwork_mode: macvlan0\nextra_hosts:\n  - nowhere\n  - db:not-an-address\nulimits: 1024");
        var errors = Texts(odd, ParseSeverity.Error);
        Assert.Contains("network_mode: macvlan0 isn't one Gitberth knows (host, none, container:name).", errors);
        Assert.Contains("extra_hosts: nowhere isn't name:address, such as db:10.1.1.20.", errors);
        Assert.Contains("extra_hosts: db:not-an-address isn't name:address, such as db:10.1.1.20.", errors);
        Assert.Contains("ulimits: give each limit by name, such as nofile: {soft: 1024, hard: 2048}.", errors);

        var half = Service("image: nginx:1.27\nulimits:\n  nofile:\n    soft: 1024\n  nproc:\n    hard: 64");
        Assert.Equal(["ulimits: nofile needs both soft and hard.", "ulimits: nproc needs both soft and hard."], Texts(half, ParseSeverity.Error));
        Assert.Empty(half.Settings.Ulimits);
    }

    [Fact]
    public void Deploy_keys_that_are_swarms_and_resources_docker_doesnt_have()
    {
        var app = Service("""
            image: nginx:1.27
            deploy:
              mode: replicated
              labels:
                com.example: x
              placement:
                constraints: [node.role == manager]
              resources:
                limits:
                  memory: 512m
                  devices: []
                reservations:
                  cpus: '0.5'
                  generic_resources:
                    - discrete_resource_spec: {kind: gpu, value: 2}
                  devices:
                    - capabilities: [tpu]
                      count: 1
                    - capabilities: [gpu]
                      driver: amd
                      options:
                        virtualization: false
                      count: 2
            """);

        var dropped = Texts(app, ParseSeverity.Dropped);
        Assert.Contains("Not carried over: deploy: mode is Swarm's.", dropped);
        Assert.Contains("Not carried over: deploy: labels are Swarm's service labels: put them under labels to label the container.", dropped);
        Assert.Contains("Not carried over: deploy: placement is Swarm's.", dropped);
        Assert.Contains("Not carried over: deploy: resources: reservations: cpus: Docker has no CPU reservation for a container.", dropped);
        Assert.Contains("Not carried over: deploy: resources: reservations: generic_resources are Swarm's.", dropped);
        Assert.Contains("Not carried over: deploy: resources: reservations: devices: devices without the gpu capability (tpu) aren't kept.", dropped);
        Assert.Equal(2, dropped.Count(d => d.StartsWith("Not carried over: deploy: resources: reservations: devices: ", StringComparison.Ordinal) && d.EndsWith("isn't kept: GPUs go through Docker's own (nvidia) request.", StringComparison.Ordinal)));
        Assert.Contains("deploy: resources: limits: devices isn't a resource Gitberth knows.", Texts(app, ParseSeverity.Error));
        Assert.Equal(512L << 20, app.Settings.Resources.MemoryBytes);
        Assert.Equal("2", app.Settings.Gpus);
    }

    [Theory]
    [InlineData("none", "no")]
    [InlineData("any", "always")]
    public void A_swarm_restart_policy_is_read_as_dockers_restart(string condition, string restart)
    {
        var app = Service($"image: nginx:1.27\ndeploy:\n  restart_policy:\n    condition: {condition}");

        Assert.Equal(new RestartSetting(restart), app.Settings.Restart);
        Assert.Contains($"deploy: restart_policy is read as restart: {restart}.", Texts(app, ParseSeverity.Note));
    }

    [Fact]
    public void Health_devices_logging_and_pull_policies_it_cant_keep()
    {
        var app = Service("""
            image: nginx:1.27
            restart: sometimes
            healthcheck:
              test: curl -f http://localhost
              colour: blue
            devices:
              - nvidia.com/gpu=all
              - not-a-device
            logging:
              driver: json-file
              rotate: daily
            """);

        var errors = Texts(app, ParseSeverity.Error);
        Assert.Contains("restart: sometimes isn't a restart policy (no, always, unless-stopped, on-failure[:times]).", errors);
        Assert.Contains("healthcheck: colour isn't a health check setting.", errors);
        Assert.Contains("devices: not-a-device isn't /dev/host[:/dev/container[:rwm]].", errors);
        Assert.Contains("logging: rotate isn't a logging setting (driver, options).", errors);
        Assert.Contains("Not carried over: devices: nvidia.com/gpu=all: a CDI device name isn't kept; give the device's path, such as /dev/dri.", Texts(app, ParseSeverity.Dropped));
        Assert.Equal(new RestartSetting(), app.Settings.Restart);

        Assert.Contains("pull_policy: never: Gitberth pulls the image when it isn't on the host, so the app can be created.", Texts(Service("image: nginx:1.27\npull_policy: never"), ParseSeverity.Note));
        Assert.Contains("pull_policy: build: Gitberth runs the image and builds nothing.", Texts(Service("image: nginx:1.27\npull_policy: build"), ParseSeverity.Note));
        Assert.Contains("pull_policy: daily: Gitberth checks for newer images itself (Updates).", Texts(Service("image: nginx:1.27\npull_policy: daily"), ParseSeverity.Note));
    }

    [Fact]
    public void Docker_run_options_written_in_odd_ways_are_read_or_refused_as_docker_would()
    {
        // -i=false: a short flag given a value; a short option at the very end has none.
        var flags = Run("-i=false -t nginx:1.27");
        Assert.False(flags.Settings.OpenStdin);
        Assert.True(flags.Settings.Tty);
        Assert.Contains("-p needs a value.", Texts(DockerRunParser.Parse("docker run -p"), ParseSeverity.Error));

        var ports = Run("-p [::1 -p [::1]:80:81:82 --expose web --expose 80/tcp nginx:1.27");
        var errors = Texts(ports, ParseSeverity.Error);
        Assert.Contains("[::1 isn't a port mapping: [address]:host:container.", errors);
        Assert.Contains("[::1]:80:81:82 isn't a port mapping: [address]:host:container.", errors);
        Assert.Contains("web isn't a port to expose: a number, a range of up to 100, and /tcp or /udp.", errors);
        Assert.Equal([new PortRule(80, "tcp", PortAccess.Internal)], ports.Settings.Ports);
    }

    [Fact]
    public void Docker_run_mounts_on_windows_paths_and_mount_options_it_drops()
    {
        var app = Run("-v C:/data:/data:ro:z -v 'data\\x:/x' "
            + "--mount 'type=bind,source=C:\\data,target=/c' "
            + "--mount type=tmpfs,target=/run,tmpfs-size=64m,tmpfs-mode=1770 "
            + "--mount type=volume,source=v1,target=/v1,volume-nocopy,volume-subpath=sub "
            + "--mount type=bind,source=/srv/b,target=/b,bind-propagation=rshared,consistency=cached,bind-recursive=disabled "
            + "--tmpfs run "
            + "nginx:1.27");

        var errors = Texts(app, ParseSeverity.Error);
        Assert.Contains("C:/data:/data:ro:z is a Windows path: give a folder on the Docker host (Linux), such as /srv/data.", errors);
        Assert.Contains("data\\x is a Windows path: give a folder on the Docker host (Linux), such as /srv/data.", errors);
        Assert.Contains("C:\\data is a Windows path: give a folder on the Docker host (Linux), such as /srv/data.", errors);
        Assert.Contains("run: a tmpfs needs an absolute path in the container, such as /run.", errors);
        var dropped = Texts(app, ParseSeverity.Dropped);
        Assert.Contains("Not carried over: tmpfs-mode=1770: the tmpfs gets Docker's default mode.", dropped);
        Assert.Contains("Not carried over: volume-nocopy: Docker copies the image's files into a new volume, as usual.", dropped);
        Assert.Contains("Not carried over: volume-subpath: the whole volume is mounted.", dropped);
        Assert.Contains("Not carried over: bind-propagation=rshared: it's mounted with Docker's default (rprivate).", dropped);
        Assert.Contains("Not carried over: consistency=cached is a Docker Desktop setting, with no effect on Linux.", dropped);
        Assert.Contains("Not carried over: bind-recursive: it's mounted as -v mounts a folder.", dropped);
        Assert.Equal(
        [
            new MountSetting(MountKind.Tmpfs, "", "/run", false, 64L << 20),
            new MountSetting(MountKind.Volume, "v1", "/v1"),
            new MountSetting(MountKind.Bind, "/srv/b", "/b"),
        ], app.Settings.Mounts);

        // A tmpfs size that isn't one.
        var sized = Run("--mount type=tmpfs,target=/cache,tmpfs-size=lots nginx:1.27");
        Assert.Contains(Texts(sized, ParseSeverity.Error), e => e.EndsWith("tmpfs-size is a size such as 64m.", StringComparison.Ordinal));
    }

    [Fact]
    public void Docker_run_times_gpus_names_variables_networks_labels_and_pairs_it_cant_read()
    {
        var times = Run("--health-cmd true --health-interval 100ns --health-timeout 1us --health-start-period 1h nginx:1.27");
        Assert.Equal(TimeSpan.FromTicks(1), times.Settings.Health.Interval);
        Assert.Equal(TimeSpan.FromTicks(10), times.Settings.Health.Timeout);
        Assert.Equal(TimeSpan.FromHours(1), times.Settings.Health.StartPeriod);

        var gpus = Run("--gpus driver=nvidia,capabilities=gpu,count=2 nginx:1.27");
        Assert.Equal("2", gpus.Settings.Gpus);
        Assert.Contains("--gpus driver=nvidia,capabilities=gpu,count=2: the GPUs get Docker's gpu capability.", Texts(gpus, ParseSeverity.Note));
        var badGpus = Run("--gpus colour=blue nginx:1.27");
        Assert.Contains("--gpus colour=blue: --gpus is all, a count (2) or device=0,1.", Texts(badGpus, ParseSeverity.Error));
        Assert.Null(badGpus.Settings.Gpus);

        var odd = Run("--name !!! -e =value --network name=back,colour=blue --network alias=db --network name=front,ip=not-ip --label =x --sysctl novalue nginx:1.27");
        var errors = Texts(odd, ParseSeverity.Error);
        Assert.Contains("--name !!!: the name needs a letter or a digit.", errors);
        Assert.Contains("-e =value: a variable is KEY=value.", errors);
        Assert.Contains("--network alias=db: name the network.", errors);
        Assert.Contains("--network name=front,ip=not-ip: ip= is an IPv4 address.", errors);
        Assert.Contains("--label =x: a label is key=value.", errors);
        Assert.Contains("--sysctl novalue: give a kernel setting as name=value, such as net.core.somaxconn=1024.", errors);
        Assert.Contains("Not carried over: the network option colour: Docker's defaults apply.", Texts(odd, ParseSeverity.Dropped));
        Assert.Null(odd.Name);
        Assert.Equal(["back", "front"], odd.Networks.Select(n => n.Name));
    }

    [Fact]
    public void Shell_words_a_paste_can_trip_over()
    {
        // A substitution left open, a $ with no name after it, an open single quote.
        var (open, openIssues) = ShellWords.Split("docker run -e A=$(date nginx");
        Assert.Equal(["docker", "run", "-e", "A="], open);
        Assert.Equal("Command substitution isn't run: paste the command with its values.", Assert.Single(openIssues).Text);

        var (dollar, dollarIssues) = ShellWords.Split("docker run -e PRICE=5$ -e N=$1 nginx");
        Assert.Equal(["docker", "run", "-e", "PRICE=5$", "-e", "N=$1", "nginx"], dollar);
        Assert.Empty(dollarIssues);

        var (quote, quoteIssues) = ShellWords.Split("docker run -e 'A=b nginx");
        Assert.Equal(["docker", "run", "-e", "A=b nginx"], quote);
        Assert.Equal("A quote isn't closed: add the ' that ends it.", Assert.Single(quoteIssues).Text);

        // In double quotes: a \ before a new line joins the lines; a `…` is a substitution, closed or not.
        var (joined, joinedIssues) = ShellWords.Split("docker run -e \"A=b\\\nc\" -e \"D=`date`e\" -e \"F=`g\" nginx");
        Assert.Equal(["docker", "run", "-e", "A=bc", "-e", "D=e", "-e", "F="], joined);
        Assert.Equal(["Command substitution isn't run: paste the command with its values.", "Command substitution isn't run: paste the command with its values.", "A quote isn't closed: add the \" that ends it."],
            joinedIssues.Select(i => i.Text));
    }
}
