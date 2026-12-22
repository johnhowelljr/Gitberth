using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Network;
using Gitberth.Security;

namespace Gitberth.Tests;

/// <summary>
/// The host is an Owner's and an Admin's (Act.Host): a Developer's settings never give an app any of it (a host folder such
/// as Docker's socket, privileged mode, devices, capabilities, the host's network…), nor change what runs in an app that
/// has it; its limits, restart policy and ports stay theirs. The security review of 2026-12-21 (RG, finding 1): a Developer
/// mounted /var/run/docker.sock into an app, opened its terminal, and reset the first Owner's password through Gitberth's
/// own container.
/// </summary>
public sealed partial class AppSettingsServiceTests
{
    private static readonly Who Developer = new(6, "dev", UserRole.Developer);
    private static readonly Who Admin = new(2, "ada", UserRole.Admin);

    private const string HostRefusal = "Developers can't give an app access to the host, or change one that has it. An Owner or Admin can do it, or give you the Admin role.";

    // sample-index with Docker's socket mounted, as an Admin set it up (Portainer, Watchtower and the like do).
    private AppView WithSocket() => Container("sample-index", AppSource.Existing, change: i =>
    {
        i["HostConfig"]!["Binds"] = new JsonArray("/var/run/docker.sock:/var/run/docker.sock");
        (i["Mounts"] as JsonArray ?? (JsonArray)(i["Mounts"] = new JsonArray())).Add(new JsonObject
        {
            ["Type"] = "bind", ["Source"] = "/var/run/docker.sock", ["Destination"] = "/var/run/docker.sock", ["RW"] = true,
        });
    });

    [Fact]
    public async Task A_developer_cant_give_an_app_dockers_socket_or_privileged_mode_and_an_admin_can()
    {
        Container("sample-index", AppSource.Existing);
        var socket = await EditAsync("sample-index", s => s with { Mounts = [.. s.Mounts, new MountSetting(MountKind.Bind, "/var/run/docker.sock", "/var/run/docker.sock")] });
        var privileged = await EditAsync("sample-index", s => s with { Privileged = true });

        using (Rights.Begin(Developer))
        {
            var plan = await _service.PlanAsync("sample-index", socket);
            Assert.False(plan.CanApply);
            Assert.Equal($"{HostRefusal} This gives sample-index the host folder /var/run/docker.sock.", Assert.Single(plan.Problems, p => p.Field == SettingField.Mounts).Message);
            // A plan without its problems (one made before the role changed) is refused all the same when it's applied.
            Assert.Equal($"{HostRefusal} This gives sample-index the host folder /var/run/docker.sock.",
                (await Assert.ThrowsAsync<RightsException>(() => _service.ApplyAsync(plan with { Problems = [] }))).Message);

            var priv = await _service.PlanAsync("sample-index", privileged);
            Assert.Equal($"{HostRefusal} This gives sample-index privileged mode.", Assert.Single(priv.Problems, p => p.Field == SettingField.Privileged).Message);
            await Assert.ThrowsAsync<RightsException>(() => _service.ApplyAsync(priv with { Problems = [] }));
        }
        // Nothing was adopted or recreated.
        Assert.Empty(_apps.Log);
        Assert.DoesNotContain("docker.sock", _engine.Get("sample-index").HostConfig["Binds"]?.ToJsonString() ?? "", StringComparison.Ordinal);

        using (Rights.Begin(Admin))
        {
            var plan = await _service.PlanAsync("sample-index", socket);
            Assert.DoesNotContain(plan.Problems, p => p.Message.Contains("host", StringComparison.Ordinal));
            Assert.True(plan.CanApply, plan.Blocked);
        }
    }

    [Theory]
    [InlineData("a host folder", "the host folder /srv/media, read-only")]
    [InlineData("a device", "the device /dev/dri")]
    [InlineData("GPUs", "GPUs (all)")]
    [InlineData("a capability", "the capability SYS_ADMIN")]
    [InlineData("the host's network", "the host's network")]
    [InlineData("another container's network", "the network of the container gitberth")]
    [InlineData("a security option", "the security option seccomp=unconfined")]
    [InlineData("a kernel setting", "the kernel setting net.ipv4.ip_forward")]
    public async Task Every_setting_that_reaches_the_host_is_refused_to_a_developer(string what, string said)
    {
        Container("sample-index", AppSource.Existing);
        var edit = await EditAsync("sample-index", s => what switch
        {
            "a host folder" => s with { Mounts = [.. s.Mounts, new MountSetting(MountKind.Bind, "/srv/media", "/media", ReadOnly: true)] },
            "a device" => s with { Devices = [new DeviceSetting("/dev/dri", "/dev/dri")] },
            "GPUs" => s with { Gpus = "all" },
            "a capability" => s with { CapAdd = ["SYS_ADMIN", "NET_BIND_SERVICE"] },
            "the host's network" => s with { NetworkMode = "host", Ports = [] },
            "another container's network" => s with { NetworkMode = "container:gitberth", Ports = [] },
            "a security option" => s with { SecurityOpt = ["no-new-privileges", "seccomp=unconfined"] },
            _ => s with { Sysctls = new Dictionary<string, string> { ["net.ipv4.ip_forward"] = "1" } },
        });

        using (Rights.Begin(Developer))
        {
            var plan = await _service.PlanAsync("sample-index", edit);
            Assert.Contains(plan.Problems, p => p.Message == $"{HostRefusal} This gives sample-index {said}.");
            await Assert.ThrowsAsync<RightsException>(() => _service.ApplyAsync(plan with { Problems = [] }));
        }
        using (Rights.Begin(Admin))
            Assert.DoesNotContain((await _service.PlanAsync("sample-index", edit)).Problems, p => p.Message.Contains("access to the host", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_developer_cant_change_what_runs_in_an_app_that_has_the_host_but_its_limits_stay_theirs()
    {
        WithSocket();

        using (Rights.Begin(Developer))
        {
            foreach (var change in new Func<ContainerSettings, ContainerSettings>[]
            {
                s => s with { Image = "docker:cli" },
                s => s with { Command = ["sh", "-c", "docker exec gitberth dotnet Gitberth.dll --reset-password admin"] },
                s => WithEnv(s, "LD_PRELOAD", "/tmp/x.so"),
                s => s with { Health = new HealthSetting(HealthMode.Custom, ["CMD-SHELL", "docker ps"]) },
            })
            {
                var plan = await _service.PlanAsync("sample-index", await EditAsync("sample-index", change));
                Assert.Contains(plan.Problems, p => p.Message == "sample-index has access to the host (the host folder /var/run/docker.sock): only an Owner or Admin "
                    + "can change what runs in it. Its limits, restart policy and ports are still yours to change.");
                await Assert.ThrowsAsync<RightsException>(() => _service.ApplyAsync(plan with { Problems = [] }));
            }
            var memory = await _service.PlanAsync("sample-index", await EditAsync("sample-index", s => s with { Resources = s.Resources with { MemoryBytes = 128L << 20 } }));
            Assert.DoesNotContain(memory.Problems, p => p.Message.Contains("host", StringComparison.Ordinal));
            Assert.True(memory.CanApply, memory.Blocked);
        }
        using (Rights.Begin(Admin))
            Assert.DoesNotContain((await _service.PlanAsync("sample-index", await EditAsync("sample-index", s => s with { Image = "docker:cli" }))).Problems,
                p => p.Message.Contains("access to the host", StringComparison.Ordinal));
    }
}
