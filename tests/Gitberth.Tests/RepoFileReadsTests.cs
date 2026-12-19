using Gitberth.Deploy;
using Gitberth.Detection;

namespace Gitberth.Tests;

/// <summary>
/// A repo's files are read at most so much: a link can point anywhere on Gitberth's host, to /dev/zero say, whose size
/// reads 0 and which never ends (the security review, 2026-12-17).
/// </summary>
public sealed class RepoFileReadsTests : IDisposable
{
    private readonly string _repo = Directory.CreateTempSubdirectory("gb-links-").FullName;

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    [Fact]
    public void A_file_is_read_up_to_its_cap_and_no_further()
    {
        var file = Path.Combine(_repo, "package.json");
        File.WriteAllText(file, "{\"name\":\"orb\"}");
        Assert.Equal("{\"name\":\"orb\"}", RepoFiles.ReadBounded(file, 64));
        // Bigger than its cap, missing, or a folder: none.
        Assert.Null(RepoFiles.ReadBounded(file, 5));
        Assert.Null(RepoFiles.ReadBounded(Path.Combine(_repo, "missing.json"), 64));
        Assert.Null(RepoFiles.ReadBounded(_repo, 64));
        // A byte order mark says its encoding, as File.ReadAllText reads one.
        File.WriteAllBytes(file, [0xEF, 0xBB, 0xBF, (byte)'o', (byte)'k']);
        Assert.Equal("ok", RepoFiles.ReadBounded(file, 64));
    }

    [Fact]
    public async Task A_link_to_a_device_or_a_pipe_reads_nothing_and_never_waits()
    {
        // Reading /dev/ptmx (or a pipe nobody writes to) never returns: a fork's package.json linked there held its deploy,
        // and a thread, forever (the verification of the security fixes, 2026-12-18). A .NET project read through one too.
        if (OperatingSystem.IsWindows()) return;
        foreach (var (name, target) in new[] { ("package.json", "/dev/ptmx"), ("composer.json", "/proc/self/fd/0"), ("web.csproj", "/dev/ptmx") })
            File.CreateSymbolicLink(Path.Combine(_repo, name), target);
        var read = Task.Run(() => (RepoFiles.ReadBounded(Path.Combine(_repo, "package.json"), RepoFiles.MaxJson),
            RepoFiles.ReadBounded(Path.Combine(_repo, "composer.json"), RepoFiles.MaxJson),
            DotNetProject.Load(RepoFiles.Scan(_repo), "web.csproj")));
        Assert.Equal((null, null, null), await read.WaitAsync(TimeSpan.FromSeconds(30)));

        // A project file of its own still reads.
        File.WriteAllText(Path.Combine(_repo, "api.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var api = DotNetProject.Load(RepoFiles.Scan(_repo), "api.csproj");
        Assert.Equal(("Microsoft.NET.Sdk.Web", "net10.0"), (api?.Sdk, api?.TargetFrameworkRaw));
    }

    [Fact]
    public async Task A_repo_whose_files_are_links_to_dev_zero_is_read_at_once_and_none_of_it_is_taken()
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var name in new[] { "package.json", "vercel.json", "Dockerfile", ".nvmrc", "tsconfig.json", "composer.json", "pnpm-workspace.yaml" })
            File.CreateSymbolicLink(Path.Combine(_repo, name), "/dev/zero");
        Assert.Null(RepoFiles.ReadBounded(Path.Combine(_repo, "package.json"), RepoFiles.MaxJson));

        // Before, the first step of a deploy (VercelEnv.Detect) read package.json to the end: about 4 GB, then Gitberth's
        // memory was gone. Now it, and the analysis, are done in moments.
        var work = Task.Run(() =>
        {
            VercelEnv.Detect(_repo, _repo);
            return new ProjectAnalyzer().Analyze(_repo);
        });
        var detection = await work.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.DoesNotContain("\0", detection.Dockerfile ?? "", StringComparison.Ordinal);
    }
}
