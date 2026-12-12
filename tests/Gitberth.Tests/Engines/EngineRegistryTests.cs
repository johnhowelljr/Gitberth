using System.Net;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Engines;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The engines Gitberth knows: which engine an answer to GET /version comes from, what each kind can do, the home engine
/// over the clients Gitberth has always used, and the registry that holds it.
/// </summary>
public sealed class EngineRegistryTests
{
    // Podman 6.2.1's answer (rootful, on Debian): Docker's shape, with Podman's own components and the API version it speaks.
    private const string PodmanVersion = """
        {"Platform":{"Name":"linux/amd64/debian-13"},"Components":[{"Name":"Podman Engine","Version":"6.2.1","Details":{"APIVersion":"6.2.1",
        "Arch":"amd64","BuildTime":"2026-11-18T09:12:44Z","Experimental":"false","GitCommit":"","GoVersion":"go1.25.4",
        "KernelVersion":"6.18.0-microsoft-standard-WSL2","MinAPIVersion":"4.0.0","Os":"linux"}},{"Name":"Conmon",
        "Version":"conmon version 2.1.13, commit: unknown","Details":{"Package":"conmon_2.1.13+ds1-1_amd64"}},{"Name":"OCI Runtime (crun)",
        "Version":"crun version 1.24\ncommit: 54693209039e5e04cbe3c8b1cd5fe2301219f0a1\nrundir: /run/crun\nspec: 1.0.0\n+SYSTEMD +SELINUX +APPARMOR +CAP +SECCOMP +EBPF +YAJL",
        "Details":{"Package":"crun_1.24-1_amd64"}}],"Version":"6.2.1","ApiVersion":"1.44","MinAPIVersion":"1.24","GitCommit":"",
        "GoVersion":"go1.25.4","Os":"linux","Arch":"amd64","KernelVersion":"6.18.0-microsoft-standard-WSL2","BuildTime":"2026-11-18T09:12:44Z"}
        """;

    // Every capability there is.
    private static readonly EngineCan Everything = Enum.GetValues<EngineCan>().Aggregate(EngineCan.None, (all, can) => all | can);

    [Fact]
    public void Dockers_answer_to_version_is_Docker()
    {
        Assert.Equal(EngineKind.Docker, HomeEngine.KindOf(DockerFixtures.Text("version.json")));
    }

    [Fact]
    public void Podmans_answer_to_version_is_Podman()
    {
        Assert.Equal(EngineKind.Podman, HomeEngine.KindOf(PodmanVersion));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Podman Engine")]
    [InlineData("{\"Components\":")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"Components\":\"Podman Engine\"}")]
    [InlineData("{\"Components\":[\"Podman Engine\",{\"Name\":7},{\"Version\":\"Podman Engine\"}]}")]
    [InlineData("{\"Components\":[{\"Name\":\"Engine\"}],\"Version\":\"Podman Engine\"}")]
    public void An_empty_or_unreadable_answer_is_Docker(string answer)
    {
        Assert.Equal(EngineKind.Docker, HomeEngine.KindOf(answer));
    }

    [Fact]
    public void Docker_can_do_everything_but_snapshots_and_an_address_of_each_containers_own()
    {
        Assert.Equal(Everything & ~(EngineCan.Snapshots | EngineCan.OwnLanAddress), HomeEngine.CanOf(EngineKind.Docker));
        Assert.True(HomeEngine.CanOf(EngineKind.Docker).HasFlag(EngineCan.PublishHostPorts | EngineCan.Compose | EngineCan.BuildKit));
    }

    [Fact]
    public void Podman_can_do_what_Docker_can_but_build_with_buildkit_of_its_own_answer_names_at_127_0_0_11_list_a_moved_tag_by_its_image_or_keep_owners_in_its_archive()
    {
        // It answers buildx's /grpc with 404 (buildx builds in a BuildKit container of its own there), its networks' names
        // are answered at their gateways (aardvark-dns), its list keeps the name a container was made from once the tag
        // names another image (Docker's says the image's ID), and its archive gives every file the container's own user and
        // writes beside the mounts of a container that isn't running (Podman 6.2.1).
        Assert.Equal(HomeEngine.CanOf(EngineKind.Docker) & ~(EngineCan.OwnBuildKit | EngineCan.EmbeddedDns | EngineCan.ListsMovedTags
            | EngineCan.ArchiveKeepsOwners), HomeEngine.CanOf(EngineKind.Podman));
        Assert.True(HomeEngine.CanOf(EngineKind.Docker).HasFlag(EngineCan.ListsMovedTags | EngineCan.ArchiveKeepsOwners));
        Assert.True(HomeEngine.CanOf(EngineKind.Podman).HasFlag(EngineCan.PublishHostPorts | EngineCan.Compose | EngineCan.BuildKit | EngineCan.Builds));
    }

    [Fact]
    public async Task What_the_home_engine_can_do_waits_for_its_answer_when_asked_so()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = new DockerApi("unix:///var/run/docker.sock", new VersionAnswers(() => answer.Task));
        var home = Home(api);

        // Can doesn't wait: Docker's until the answer comes. ReadCanAsync does.
        Assert.Equal(HomeEngine.CanOf(EngineKind.Docker), home.Can);
        var reading = home.ReadCanAsync();
        Assert.False(reading.IsCompleted);

        answer.SetResult(EngineAnswers.Json(PodmanVersion));
        Assert.Equal(HomeEngine.CanOf(EngineKind.Podman), await reading);
        Assert.Equal(HomeEngine.CanOf(EngineKind.Podman), home.Can);
    }

    [Fact]
    public void A_Proxmox_server_is_never_the_home_engine_so_it_can_do_nothing_as_one()
    {
        Assert.Equal(EngineCan.None, HomeEngine.CanOf(EngineKind.ProxmoxLxc));
    }

    [Fact]
    public async Task The_home_engine_is_Podman_when_its_answer_says_so()
    {
        var engine = VersionAnswers.With(PodmanVersion);
        using var api = new DockerApi("unix:///var/run/docker.sock", engine);
        var home = Home(api);

        Assert.Equal(EngineKind.Podman, await home.ReadKindAsync());
        Assert.Equal(EngineKind.Podman, home.Kind);
        Assert.Equal(HomeEngine.CanOf(EngineKind.Podman), home.Can);
        Assert.Equal(1, engine.Asked);
    }

    [Fact]
    public async Task The_home_engine_reads_the_version_DockerApi_asked_for_and_never_asks_again()
    {
        var engine = VersionAnswers.With(DockerFixtures.Text("version.json"));
        using var api = new DockerApi("unix:///var/run/docker.sock", engine);
        Assert.Equal(new Version(1, 56), await api.ApiVersionAsync());
        var home = Home(api);

        // Known at once: DockerApi's own answer, kept from its ask for the API version.
        Assert.Equal(EngineKind.Docker, home.Kind);
        Assert.Equal(EngineKind.Docker, await home.ReadKindAsync());
        Assert.Equal(HomeEngine.CanOf(EngineKind.Docker), home.Can);
        Assert.Equal(1, engine.Asked);
    }

    [Fact]
    public async Task The_home_engine_is_Docker_until_its_answer_comes()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new VersionAnswers(() => answer.Task);
        using var api = new DockerApi("unix:///var/run/docker.sock", engine);
        var home = Home(api);

        Assert.Equal(EngineKind.Docker, home.Kind);
        var reading = home.ReadKindAsync();
        Assert.False(reading.IsCompleted);
        Assert.Equal(EngineKind.Docker, home.Kind);

        answer.SetResult(EngineAnswers.Json(PodmanVersion));
        Assert.Equal(EngineKind.Podman, await reading);
        Assert.Equal(EngineKind.Podman, home.Kind);
        // One ask for all of them.
        Assert.Equal(1, engine.Asked);
    }

    [Fact]
    public async Task The_home_engine_is_Docker_while_its_version_cant_be_read_and_reads_it_again_when_next_asked()
    {
        var up = false;
        var engine = new VersionAnswers(() => up
            ? Task.FromResult(EngineAnswers.Json(PodmanVersion))
            : throw new HttpRequestException("Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?"));
        using var api = new DockerApi("unix:///var/run/docker.sock", engine);
        var home = Home(api);

        Assert.Equal(EngineKind.Docker, home.Kind);
        Assert.Equal(EngineKind.Docker, await home.ReadKindAsync());
        Assert.Equal(EngineKind.Docker, home.Kind);
        Assert.Equal(HomeEngine.CanOf(EngineKind.Docker), home.Can);

        up = true;
        Assert.Equal(EngineKind.Podman, await home.ReadKindAsync());
        Assert.Equal(EngineKind.Podman, home.Kind);
    }

    [Fact]
    public async Task An_answer_that_isnt_readable_is_Docker()
    {
        using var api = new DockerApi("unix:///var/run/docker.sock", VersionAnswers.With("this isn't JSON"));

        Assert.Equal(EngineKind.Docker, await Home(api).ReadKindAsync());
    }

    [Fact]
    public void The_home_engine_is_the_clients_Gitberth_has_always_used()
    {
        using var api = new DockerApi("unix:///var/run/docker.sock", VersionAnswers.With(DockerFixtures.Text("version.json")));
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() });
        var recreate = new DockerEngine(api);
        var home = new HomeEngine(api, cli, recreate);

        Assert.Equal("home", home.Id);
        Assert.Equal(HomeEngine.HomeId, home.Id);
        Assert.Equal("This host", home.Name);
        Assert.Same(api, home.Api);
        Assert.Same(cli, home.Cli);
        Assert.Same(recreate, home.Recreate);
        Assert.Same(api.Containers, home.Containers);
    }

    [Fact]
    public void The_registry_holds_the_home_engine_alone_and_every_app_is_on_it()
    {
        using var api = new DockerApi("unix:///var/run/docker.sock", VersionAnswers.With(DockerFixtures.Text("version.json")));
        var home = Home(api);
        IEngines engines = new EngineRegistry(home);

        Assert.Same(home, engines.Home);
        Assert.Same(home, Assert.Single(engines.All));
        Assert.Same(home, engines.Get("home"));
        Assert.Null(engines.Get("nope"));
        Assert.Null(engines.Get("HOME"));
        Assert.Null(engines.Get(""));
        Assert.Same(home, engines.For(new AppDefinition { Name = "orb", Slug = "orb" }));
        Assert.Same(home, engines.For(new AppDefinition { Name = "Kanban", Slug = "kanban", Owner = "acme", Repo = "kanban" }));
    }

    private static HomeEngine Home(DockerApi api) =>
        new(api, new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() }) { Runner = (_, _, _) => throw new InvalidOperationException("No docker CLI here.") },
            new DockerEngine(api));

    /// <summary>An engine that answers GET /version only, as <paramref name="answer"/> says, and counts the asks.</summary>
    private sealed class VersionAnswers(Func<Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        private int _asked;

        /// <summary>One that always answers with <paramref name="json"/>.</summary>
        public static VersionAnswers With(string json) => new(() => Task.FromResult(EngineAnswers.Json(json)));

        public int Asked => Volatile.Read(ref _asked);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _asked);
            return request.RequestUri!.AbsolutePath == "/version"
                ? answer()
                : Task.FromResult(EngineAnswers.Error(HttpStatusCode.NotFound, $"Nothing but /version here, not {request.RequestUri.AbsolutePath}."));
        }
    }
}
