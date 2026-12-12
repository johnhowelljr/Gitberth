using System.Net.Sockets;
using Gitberth.Docker;
using Gitberth.Railpack;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What RailpackPlannerTests left: a repo outside Gitberth's data folder (no sandbox to plan in), prepare ending well without
/// its plan, failing in a way nothing names, ending with an exit code of its own, or leaving a plan that can't be read; an
/// info file that isn't JSON; and mise linked where Railpack looks for it outside a container, or not when its folder
/// can't be made (Linux).
/// </summary>
public sealed partial class RailpackPlannerTests
{
    private static RailpackPlanRequest Bare(string repo) => new(repo, "", [], false, []);

    [Fact]
    public void A_folder_that_cant_be_listed_shows_no_pattern_markers()
    {
        var folder = Path.GetTempPath();
        // Gone between the look and the listing, or not ours to list: the markers found by name still count, none by pattern.
        Assert.Empty(RailpackProviders.Markers("Dotnet", folder, (_, _) => throw new DirectoryNotFoundException("The folder went away.")));
        Assert.Empty(RailpackProviders.Markers("Dotnet", folder, (_, _) => throw new UnauthorizedAccessException("Access to the path is denied.")));
    }

    [Fact]
    public async Task A_repo_outside_gitberths_data_folder_has_no_sandbox_to_plan_in()
    {
        var (planner, docker) = Planner();
        var outside = Path.Combine(Path.GetTempPath(), "gitberth-rp-outside-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(outside);
        try
        {
            var plan = await planner.PlanAsync(Bare(outside), null, CancellationToken.None);

            Assert.Equal((false, RailpackFailure.NoSandbox), (plan.Ok, plan.Failure));
            Assert.Contains("Gitberth couldn't find where its data folder is on the Docker host.", plan.Error, StringComparison.Ordinal);
            Assert.Empty(docker.Helpers);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task Prepare_ending_without_its_plan_failing_unnamed_or_with_its_own_exit_code_says_what_it_can()
    {
        var (planner, docker) = Planner();
        docker.Runs.Enqueue(new Run(0));
        docker.Runs.Enqueue(new Run(1, StdErr: "panic: the provider list is in an order nobody expected\n"));
        docker.Runs.Enqueue(new Run(2, StdOut: "Planning\n  step one\n  the last thing it said  \n\n"));
        docker.Runs.Enqueue(new Run(3));

        var noPlan = await planner.PlanAsync(Request(), null, CancellationToken.None);
        var unnamed = await planner.PlanAsync(Request(), null, CancellationToken.None);
        var ownCode = await planner.PlanAsync(Request(), null, CancellationToken.None);
        var silent = await planner.PlanAsync(Request(), null, CancellationToken.None);

        Assert.Equal((RailpackFailure.Other, RailpackText.CantBuild("it ended without writing its plan.")), (noPlan.Failure, noPlan.Error));
        Assert.Equal(RailpackFailure.Other, unnamed.Failure);
        Assert.Contains("the provider list is in an order nobody expected", unnamed.Error, StringComparison.Ordinal);
        Assert.Equal(RailpackText.CantBuild("the last thing it said"), ownCode.Error);
        Assert.Equal(RailpackText.CantBuild("prepare ended with exit code 3."), silent.Error);
    }

    [Fact]
    public async Task A_plan_that_cant_be_read_is_no_plan_and_an_info_file_that_isnt_json_is_none()
    {
        Assert.Null(RailpackInfoParser.ParseObject("{\"provider\": [not json"));
        var held = new List<IDisposable>();
        try
        {
            // prepare, outside a container: its plan is there, but can't be read (a socket on Linux, a file held open elsewhere).
            var (planner, _) = Planner(container: false, inProcess: (_, args, _, _) =>
            {
                var planOut = args[args.ToList().IndexOf("--plan-out") + 1];
                if (OperatingSystem.IsLinux())
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    socket.Bind(new UnixDomainSocketEndPoint(planOut));
                    held.Add(socket);
                }
                else held.Add(new FileStream(planOut, FileMode.Create, FileAccess.ReadWrite, FileShare.None));
                File.WriteAllText(args[args.ToList().IndexOf("--info-out") + 1], "{}");
                return Task.FromResult(new ProcessResult(0, "", ""));
            });

            var plan = await planner.PlanAsync(Request(), null, CancellationToken.None);

            Assert.Equal((false, RailpackText.CantBuild("it ended without writing its plan.")), (plan.Ok, plan.Error));
        }
        finally
        {
            foreach (var h in held) h.Dispose();
        }
    }

    [Fact]
    public async Task Outside_a_container_mise_is_linked_where_railpack_looks_and_a_folder_that_cant_be_made_is_left()
    {
        // Gitberth's own copy of mise, as the image has it (Linux: Windows never links it).
        var mise = Path.Combine(_data, "mise-bin");
        File.WriteAllText(mise, "#!/bin/sh\n");
        var links = Path.Combine(_data, "railpack", "mise");
        var ran = 0;
        Task<ProcessResult> Prepare(string _, IReadOnlyList<string> __, ProcessOptions ___, CancellationToken ____)
        {
            ran++;
            return Task.FromResult(new ProcessResult(2, "", "stopped here"));
        }
        var options = new GitberthOptions { DataDir = _data, RunningInContainer = false };
        var cli = new DockerCli(options);
        RailpackPlanner With(string folder) => new(TestEngines.Home(cli: cli), new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance), options, NullLogger<RailpackPlanner>.Instance)
        {
            RetryDelay = TimeSpan.Zero, InProcessRunner = Prepare, MisePath = mise, MiseLinks = folder,
        };

        await With(links).PlanAsync(Request(), null, CancellationToken.None);
        if (OperatingSystem.IsLinux())
            Assert.Equal(mise, new FileInfo(Path.Combine(links, $"mise-{RailpackRelease.MiseVersion}")).LinkTarget);

        // Its folder can't be made (a file is where it would go): prepare runs all the same.
        var blocked = Path.Combine(_data, "railpack-file");
        File.WriteAllText(blocked, "");
        await With(Path.Combine(blocked, "mise")).PlanAsync(Request(), null, CancellationToken.None);
        Assert.Equal(2, ran);
    }
}
