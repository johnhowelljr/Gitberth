using Gitberth.Agent;

namespace Gitberth.Tests.Agent;

/// <summary>run.json as the agent reads it, the image's stop signal, the user it runs as, and the environment it gives.</summary>
public sealed class AgentRunSpecTests
{
    [Fact]
    public void Reads_runjson_in_docker_image_inspects_own_shape()
    {
        var spec = RunSpec.Parse("""
            {
              "Entrypoint": ["docker-entrypoint.sh"], "Cmd": ["node", "server.js"], "WorkingDir": "/app", "User": "node",
              "StopSignal": "SIGQUIT", "Env": ["IGNORED=1"], "Labels": {"also": "ignored"},
              "Healthcheck": {"Test": ["CMD-SHELL", "curl -f http://localhost/ || exit 1"], "Interval": 10000000000, "Timeout": 2000000000,
                              "StartPeriod": 5000000000, "StartInterval": 1000000000, "Retries": 4}
            }
            """);

        Assert.Equal(["docker-entrypoint.sh", "node", "server.js"], spec.Command());
        Assert.Equal(("/app", "node", 3), (spec.Folder(), spec.User, spec.StopSignalNumber()));
        var health = Assert.IsType<HealthConfig>(spec.Health());
        Assert.Equal(["/bin/sh", "-c", "curl -f http://localhost/ || exit 1"], health.Command());
        Assert.Equal((TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), 4),
            (health.IntervalOr30s, health.TimeoutOr30s, health.StartPeriodOr0, health.StartIntervalOr5s, health.RetriesOr3));
    }

    [Fact]
    public void Fills_in_dockers_defaults_for_what_the_image_leaves_out()
    {
        var spec = RunSpec.Parse("""{"Cmd": ["sh"], "Healthcheck": {"Test": ["CMD", "true", "now"]}}""");

        Assert.Equal(["sh"], spec.Command());
        Assert.Equal(("/", null, 15), (spec.Folder(), spec.User, spec.StopSignalNumber()));
        var health = spec.Health()!;
        Assert.Equal(["true", "now"], health.Command());
        Assert.Equal((TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.Zero, TimeSpan.FromSeconds(5), 3),
            (health.IntervalOr30s, health.TimeoutOr30s, health.StartPeriodOr0, health.StartIntervalOr5s, health.RetriesOr3));
        Assert.Equal(["only", "entrypoint"], RunSpec.Parse("""{"Entrypoint": ["only", "entrypoint"], "Cmd": null}""").Command());
    }

    [Theory]
    [InlineData("""{"Cmd": ["x"], "Healthcheck": null}""")]
    [InlineData("""{"Cmd": ["x"], "Healthcheck": {"Test": ["NONE"]}}""")]
    [InlineData("""{"Cmd": ["x"], "Healthcheck": {"Test": []}}""")]
    [InlineData("""{"Cmd": ["x"], "Healthcheck": {"Test": ["CMD"]}}""")]
    [InlineData("""{"Cmd": ["x"], "Healthcheck": {"Test": ["SOMETHING", "x"]}}""")]
    public void Has_no_health_check_when_the_image_has_none_or_turns_it_off(string json) => Assert.Null(RunSpec.Parse(json).Health());

    [Theory]
    [InlineData("not json", "isn't valid JSON")]
    [InlineData("null", "empty (null)")]
    [InlineData("""{"WorkingDir": "/app"}""", "no command")]
    [InlineData("""{"Cmd": [], "Entrypoint": []}""", "no command")]
    [InlineData("""{"Cmd": ["x"], "StopSignal": "SIGNOPE"}""", "SIGNOPE isn't a signal")]
    public void Says_why_a_runjson_cant_be_used(string json, string why) =>
        Assert.Contains(why, Assert.Throws<RunSpecException>(() => RunSpec.Parse(json)).Message);

    [Fact]
    public void Loads_runjson_from_its_file_and_says_when_it_cant_read_it()
    {
        var dir = Directory.CreateTempSubdirectory("gbagent-spec-").FullName;
        try
        {
            var path = Path.Combine(dir, "run.json");
            File.WriteAllText(path, """{"Cmd": ["sh", "-c", "true"]}""");
            Assert.Equal(["sh", "-c", "true"], RunSpec.Load(path).Command());
            Assert.Contains("can't be read", Assert.Throws<RunSpecException>(() => RunSpec.Load(Path.Combine(dir, "missing.json"))).Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("SIGTERM", 15)]
    [InlineData("TERM", 15)]
    [InlineData("sigquit", 3)]
    [InlineData("9", 9)]
    [InlineData(" SIGUSR1 ", 10)]
    [InlineData("SIGPWR", 30)]
    [InlineData("SIGRTMIN", 34)]
    [InlineData("RTMIN+3", 37)]
    [InlineData("SIGRTMAX", 64)]
    [InlineData("SIGRTMAX-2", 62)]
    [InlineData("CLD", 17)]
    public void Reads_a_signal_as_docker_names_it(string name, int number) => Assert.Equal(number, Signals.Parse(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SIGNOPE")]
    [InlineData("0")]
    [InlineData("65")]
    [InlineData("RTMIN+40")]
    [InlineData("RTMAX+1")]
    [InlineData("RTMIN-1")]
    [InlineData("RTMINx")]
    public void Reads_no_signal_from_what_names_none(string? name) => Assert.Null(Signals.Parse(name));

    private const string Passwd = """
        root:x:0:0:root:/root:/bin/sh
        # a comment
        daemon:x:1:1:daemon:/usr/sbin:/usr/sbin/nologin

        node:x:1000:1000::/home/node:/bin/sh
        nobody:x:65534:65534:nobody:/nonexistent:/usr/sbin/nologin
        nohome:x:1001:1001::
        """;

    private const string Group = """
        root:x:0:root
        bin:x:1:root,daemon
        node:x:1000:
        audio:x:29:node,other
        video:x:44:other,node
        nogroup:x:65534:
        staff:x:50:
        """;

    [Theory]
    [InlineData("node", 1000u, 1000u, "29,44", "/home/node")]
    [InlineData("1000", 1000u, 1000u, "29,44", "/home/node")]
    [InlineData("root", 0u, 0u, "0,1", "/root")]
    [InlineData("", 0u, 0u, "0,1", "/root")]
    [InlineData("node:staff", 1000u, 50u, "", "/home/node")]
    [InlineData("node:50", 1000u, 50u, "", "/home/node")]
    [InlineData("node:4242", 1000u, 4242u, "", "/home/node")]
    [InlineData("5000", 5000u, 0u, "", "/")]
    [InlineData("5000:5000", 5000u, 5000u, "", "/")]
    [InlineData("nohome", 1001u, 1001u, "", "/")]
    public void Works_out_a_user_as_docker_does(string spec, uint uid, uint gid, string groups, string home)
    {
        var ids = Users.Resolve(spec, Passwd, Group);

        Assert.Equal((uid, gid, groups, home), (ids.Uid, ids.Gid, string.Join(',', ids.Groups), ids.Home));
    }

    [Theory]
    [InlineData("nope", "unable to find user nope: no matching entries in passwd file")]
    [InlineData("node:nogroupnamed", "unable to find group nogroupnamed: no matching entries in group file")]
    public void Says_in_dockers_words_when_a_user_isnt_there(string spec, string why) =>
        Assert.Equal(why, Assert.Throws<UserException>(() => Users.Resolve(spec, Passwd, Group)).Message);

    [Fact]
    public void Works_out_a_uid_without_passwd_and_a_group_without_group()
    {
        Assert.Equal((7u, 0u), (Users.Resolve("7", null, null).Uid, Users.Resolve("7", null, null).Gid));
        Assert.Equal((7u, 8u), (Users.Resolve("7:8", null, null).Uid, Users.Resolve("7:8", null, null).Gid));
        // The container's own files: root is always there.
        if (OperatingSystem.IsLinux()) Assert.Equal(0u, Users.Resolve("0").Uid);
    }

    [Fact]
    public void Writes_and_reads_a_user_on_the_helpers_command_line()
    {
        var ids = new UserIds(1000, 1000, [29, 44], "/home/node");
        Assert.Equal("1000:1000:29,44", ids.ToString());
        Assert.True(UserIds.TryParse("1000:1000:29,44", out var back));
        Assert.Equal((1000u, 1000u), (back.Uid, back.Gid));
        Assert.Equal([29u, 44u], back.Groups);
        Assert.True(UserIds.TryParse("5:6", out var plain) && plain.Groups.Length == 0);
        Assert.True(UserIds.TryParse("5:6:", out var empty) && empty.Groups.Length == 0);
        foreach (var bad in new[] { "", "5", "a:6", "5:b", "5:6:x", "1:2:3:4" }) Assert.False(UserIds.TryParse(bad, out _), bad);
        Assert.Equal(new UserIds(1, 2, [3], "/"), new UserIds(1, 2, [3], "/"));
        Assert.NotEqual(new UserIds(1, 2, [3], "/"), new UserIds(1, 2, [4], "/"));
        Assert.Equal(new UserIds(1, 2, [3], "/").GetHashCode(), new UserIds(1, 2, [3], "/").GetHashCode());
        Assert.False(new UserIds(1, 2, [], "/").Equals(null));
    }

    [Fact]
    public void Gives_the_app_and_execs_the_containers_environment_without_the_agents_own()
    {
        var container = ChildEnv.Without(new Dictionary<string, string>
        {
            ["GITBERTH_AGENT_KEY"] = "the-key", ["GITBERTH_AGENT_DEBUG"] = "1", ["APP_TOKEN"] = "kept", ["PATH"] = "/custom/bin", ["GITBERTH_URL"] = "kept too",
        });
        Assert.Equal(["APP_TOKEN", "GITBERTH_URL", "PATH"], container.Keys);

        var env = ChildEnv.For(container, ["EXTRA=1", "APP_TOKEN=over", "NOEQUALS", "=novalue", "GITBERTH_AGENT_KEY=smuggled"], new UserIds(1000, 1000, [], "/home/node"), tty: true);
        Assert.Equal(["APP_TOKEN=over", "EXTRA=1", "GITBERTH_URL=kept too", "HOME=/home/node", "PATH=/custom/bin", "TERM=xterm"], env);
        Assert.DoesNotContain(env, e => e.Contains("the-key", StringComparison.Ordinal) || e.Contains("smuggled", StringComparison.Ordinal));

        // What Docker adds when it's missing: PATH, root's HOME, and no TERM without a terminal; an exec's TERM wins.
        Assert.Equal(["HOME=/root", $"PATH={Spawn.DefaultPath}"], ChildEnv.For(new Dictionary<string, string>(), null, null, tty: false));
        Assert.Contains("TERM=xterm-256color", ChildEnv.For(new Dictionary<string, string>(), ["TERM=xterm-256color"], null, tty: true));
        Assert.Contains("HOME=/", ChildEnv.For(new Dictionary<string, string> { ["HOME"] = "/" }, null, null, tty: false));

        Assert.Equal("/custom/bin", ChildEnv.Value(env, "PATH"));
        Assert.Null(ChildEnv.Value(env, "PAT"));
        Assert.Equal("2", ChildEnv.Value(["A=1", "A=2"], "A"));
        Assert.DoesNotContain(ChildEnv.Container().Keys, k => k.StartsWith(ChildEnv.AgentPrefix, StringComparison.Ordinal));
    }
}
