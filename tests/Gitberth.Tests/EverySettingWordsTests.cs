using System.Reflection;
using Gitberth.Apps;
using Gitberth.Network;

namespace Gitberth.Tests;

/// <summary>
/// Every container setting as the words and YAML say it: the Compose snippet for each field Compose's file has a key for
/// (and what's left out or written as a comment), what a change makes of a container's settings field by field, and the
/// CHANGE lines and summary for each field. Pure.
/// </summary>
public sealed class EverySettingWordsTests
{
    private static ComposeService Media()
    {
        var inspect = DockerFixtures.Inspect("sample-index");
        var labels = inspect["Config"]!["Labels"]!.AsObject();
        labels["com.docker.compose.project"] = "media";
        labels["com.docker.compose.service"] = "web";
        labels["com.docker.compose.project.config_files"] = "/opt/media/compose.yml";
        labels["com.docker.compose.project.working_dir"] = "/opt/media";
        return ComposeService.Of(inspect)!;
    }

    private static readonly IReadOnlySet<SettingField> All = Enum.GetValues<SettingField>().ToHashSet();

    // A container with a value of its own for every setting.
    private static readonly ContainerSettings Full = new()
    {
        Image = "acme/web:2",
        Entrypoint = ["/entry.sh", "--token", "s3cr3t-token-1"],
        Command = ["serve", "--port", "8080"],
        WorkingDir = "/srv/app",
        User = "1000:1000",
        Env = [new EnvSetting("MODE", "live")],
        Ports = [new PortRule(8080, "tcp", PortAccess.Lan, 8080), new PortRule(9090, "udp", PortAccess.Internal)],
        Mounts = [new MountSetting(MountKind.Volume, "data", "/data"), new MountSetting(MountKind.Tmpfs, "", "/tmp", TmpfsBytes: 64L << 20)],
        NetworkMode = "host",
        Hostname = "web",
        Domainname = "example.internal",
        ExtraHosts = ["db:10.0.0.5"],
        Dns = ["1.1.1.1"],
        DnsSearch = ["example.internal"],
        DnsOptions = ["ndots:2"],
        Restart = new RestartSetting("on-failure", 5),
        Resources = new ResourceSetting(MemoryBytes: 1L << 30, MemoryReservationBytes: 512L << 20, MemorySwapBytes: -1, Cpus: 2, CpuShares: 512, CpusetCpus: "0-1", PidsLimit: 200),
        ShmSizeBytes = 256L << 20,
        Ulimits = [new UlimitSetting("nofile", 1024, 4096)],
        Health = new HealthSetting(HealthMode.Custom, ["CMD", "curl", "-f", "http://localhost/health"], TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1500), 3,
            TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2)),
        Labels = new Dictionary<string, string> { ["team"] = "media", ["api-token"] = "s3cr3t-label" },
        Devices = [new DeviceSetting("/dev/fuse", "/dev/fuse"), new DeviceSetting("/dev/sda", "/dev/xvda", "r")],
        Gpus = "2",
        CapAdd = ["NET_ADMIN"],
        CapDrop = ["MKNOD"],
        Privileged = true,
        SecurityOpt = ["no-new-privileges:true"],
        ReadOnlyRootfs = true,
        Init = true,
        Sysctls = new Dictionary<string, string> { ["net.core.somaxconn"] = "1024" },
        Logging = new LogSetting("json-file", new Dictionary<string, string> { ["max-size"] = "10m", ["labels"] = "team" }),
        StopSignal = "SIGINT",
        StopTimeoutSeconds = -1,
        Tty = true,
        OpenStdin = true,
    };

    [Fact]
    public void A_compose_snippet_writes_a_key_for_every_setting_compose_has_and_hides_secrets_in_the_command_and_labels()
    {
        var yaml = ComposeSnippet.For(Media(), Full, All, []);
        foreach (var expected in new[]
        {
            "image: \"acme/web:2\"", "entrypoint: [/entry.sh, --token, ", "command: [serve, --port, \"8080\"]", "working_dir: /srv/app", "user: \"1000:1000\"",
            "network_mode: host", "hostname: web", "domainname: example.internal", "extra_hosts: [", "dns: [", "dns_search: [example.internal]", "dns_opt: [",
            "pids_limit: 200", "shm_size: 256m", "ulimits:\n      nofile:\n        soft: 1024\n        hard: 4096", "start_period: 20s", "start_interval: 2s",
            "timeout: 1500ms", "devices: [", "gpus: \"2\"", "cap_add: [NET_ADMIN]", "cap_drop: [MKNOD]", "privileged: true", "security_opt: [", "read_only: true",
            "init: true", "sysctls:\n      net.core.somaxconn: \"1024\"", "stop_signal: SIGINT", "stop_grace_period: 1000000h", "tty: true", "stdin_open: true",
            "mem_reservation: 512m", "memswap_limit: -1", "cpu_shares: 512", "cpuset: \"0-1\"",
        })
            Assert.True(yaml.Contains(expected, StringComparison.Ordinal), $"No \"{expected}\" in:\n{yaml}");
        Assert.DoesNotContain("s3cr3t", yaml);
        Assert.Contains("are hidden: keep them as your file has them.", yaml);

        // What a setting goes back to: the image's, none or Docker's default.
        var bare = new ContainerSettings { Image = "acme/web:2", Health = new HealthSetting(HealthMode.Disabled), StopTimeoutSeconds = 30 };
        var back = ComposeSnippet.For(Media(), bare, All, []);
        foreach (var expected in new[]
        {
            "entrypoint: null", "command: null", "environment: {}", "ports: []", "volumes: []", "network_mode: bridge", "pids_limit: -1", "shm_size: 64m",
            "ulimits: {}", "healthcheck:\n      disable: true", "labels: {}", "devices: []", "# gpus: remove the service's gpus key", "privileged: false",
            "sysctls: {}", "stop_grace_period: 30s", "tty: false",
        })
            Assert.True(back.Contains(expected, StringComparison.Ordinal), $"No \"{expected}\" in:\n{back}");
        Assert.DoesNotContain("working_dir", back);
        Assert.DoesNotContain("hostname", back);

        Assert.Contains("# healthcheck: remove the service's healthcheck key, so the image's applies",
            ComposeSnippet.For(Media(), bare with { Health = new HealthSetting(HealthMode.Image), Gpus = "all" }, new HashSet<SettingField> { SettingField.Health }, []));
        Assert.Contains("gpus: all", ComposeSnippet.For(Media(), bare with { Gpus = "all" }, new HashSet<SettingField> { SettingField.Gpus }, []));
    }

    [Fact]
    public void A_change_takes_each_field_it_names_from_what_was_wanted_and_leaves_the_rest()
    {
        var live = new ContainerSettings { Image = "acme/web:1" };
        var merged = SettingsDiff.Merge(live, Full, new HashSet<SettingField>(All) { (SettingField)999 });
        Assert.Empty(SettingsDiff.Changed(merged, Full));
        Assert.Equal(live, SettingsDiff.Merge(live, Full, new HashSet<SettingField> { (SettingField)999 }));
    }

    [Fact]
    public void Every_field_has_a_change_line_and_a_noun_in_the_summary()
    {
        var before = new ContainerSettings { Image = "acme/web:1" };
        var lines = SettingsDiff.Lines(before, Full, All, [], _ => ApplyKind.Recreate);
        Assert.Equal(["Image", "Entrypoint", "Command", "Working directory", "User", "Added MODE", "Ports", "Storage", "Network mode", "Hostname", "Extra hosts", "DNS",
            "Restart policy", "Memory limit", "CPU limit", "Process limit", "Shared memory", "Ulimits", "Health check", "Labels", "Devices", "GPUs", "Capabilities",
            "Privileged", "Security options", "Read-only root", "Init", "Sysctls", "Logging", "Stop", "Terminal"], lines.Select(l => l.Label));
        var after = lines.ToDictionary(l => l.Label, l => l.After);
        Assert.Equal(("web.example.internal", "1.1.1.1, search example.internal and option ndots:2", "On failure, 5 tries", "TTY, stdin open", "SIGINT, waits -1 s"),
            (after["Hostname"], after["DNS"], after["Restart policy"], after["Terminal"], after["Stop"]));
        Assert.Equal(("the image's", "the image's", "bridge", "Docker's default"),
            (lines.Single(l => l.Label == "Working directory").Before, lines.Single(l => l.Label == "User").Before,
             lines.Single(l => l.Label == "Network mode").Before, lines.Single(l => l.Label == "Hostname").Before));
        Assert.Equal(["TTY", "stdin open", "none"], new[] { Full with { OpenStdin = false }, Full with { Tty = false }, Full with { Tty = false, OpenStdin = false } }
            .Select(s => SettingsDiff.Lines(before, s, new HashSet<SettingField> { SettingField.Terminal }, [], _ => ApplyKind.Recreate).Single().After));
        Assert.Equal("On failure", SettingsDiff.RestartWords("on-failure"));

        Assert.Equal("31 setting changes", SettingsDiff.Summary(before, Full, All));
        foreach (var field in All)
            Assert.StartsWith("changed ", SettingsDiff.Summary(before, Full, new HashSet<SettingField> { field }));
        Assert.Equal("changed the user, the network mode and the hostname",
            SettingsDiff.Summary(before, Full, new HashSet<SettingField> { SettingField.User, SettingField.NetworkMode, SettingField.Hostname }));
    }

    [Fact]
    public void A_field_value_the_enum_doesnt_name_is_no_difference_and_is_said_by_its_number()
    {
        var unknown = (SettingField)999;
        object? Call(string name, params object[] args) =>
            typeof(SettingsDiff).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args);
        Assert.Equal(true, Call("Same", unknown, new ContainerSettings(), Full));
        Assert.Equal("999", Call("Label", unknown));
        Assert.Equal("999", Call("Noun", unknown));
        Assert.Equal("", Call("Text", unknown, Full, Array.Empty<string>()));
    }
}
