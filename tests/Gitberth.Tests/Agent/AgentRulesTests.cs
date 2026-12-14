using System.Reflection;
using System.Text.RegularExpressions;
using Gitberth.Agent;

namespace Gitberth.Tests.Agent;

/// <summary>
/// What the agent must never use, each learned the hard way: in a static program, System.Security.Cryptography goes
/// through OpenSSL, which it can't load (the agent crashes at its first exec); System.Diagnostics.Process, Console's
/// terminal handling and a PosixSignalRegistration for SIGCHLD each make .NET install its own SIGCHLD handler, which as
/// PID 1 reaps every child itself and drops their exit codes (the agent never learns its app ended).
/// </summary>
public sealed class AgentRulesTests
{
    [Fact]
    public void References_neither_cryptography_nor_process_nor_console()
    {
        var references = typeof(AgentProgram).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();

        Assert.DoesNotContain("System.Security.Cryptography", references);
        Assert.DoesNotContain("System.Diagnostics.Process", references);
        Assert.DoesNotContain("System.Console", references);
        Assert.Equal("gitberth-agent", typeof(AgentProgram).Assembly.GetName().Name);
    }

    [Fact]
    public void Registers_no_handler_of_dotnets_for_sigchld()
    {
        var src = Path.Combine(RepoRoot(), "src", "Gitberth.Agent");
        var files = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(src, f).Split(Path.DirectorySeparatorChar, '/').Any(p => p is "bin" or "obj")).ToList();
        Assert.True(files.Count > 15, $"Only {files.Count} source files under {src}.");

        var found = files.Where(f => File.ReadAllText(f).Contains("PosixSignal.SIGCHLD", StringComparison.Ordinal)
                                     || File.ReadAllText(f).Contains("(PosixSignal)17", StringComparison.Ordinal)
                                     || File.ReadAllText(f).Contains("(PosixSignal)Libc.SIGCHLD", StringComparison.Ordinal)).ToList();
        Assert.Empty(found);
    }

    [Fact]
    public void Is_built_on_the_builders_own_platform_so_no_builder_needs_emulation_for_it()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepoRoot(), "Dockerfile")).Replace("\r\n", "\n");

        // A stage tied to one platform runs that platform's programs: an arm64 machine without amd64 emulation (Raspberry Pi
        // OS, a plain Docker Engine) couldn't build Gitberth's image from its folder, which install.sh supports there.
        Assert.DoesNotMatch(new Regex(@"(?m)^FROM --platform=(?!\$BUILDPLATFORM )"), dockerfile);
        Assert.Matches(new Regex(@"(?m)^FROM --platform=\$BUILDPLATFORM mcr\.microsoft\.com/dotnet/sdk:10\.0-alpine AS agent$"), dockerfile);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "Gitberth.Agent", "Gitberth.Agent.csproj"))) return dir.FullName;
        throw new DirectoryNotFoundException("The repo (src/Gitberth.Agent) wasn't found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Says_why_a_thread_of_its_own_stopped_and_goes_on()
    {
        var thread = AgentThreads.Start("doomed", () => throw new InvalidOperationException("on purpose"));
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal("doomed", thread.Name);
        Assert.False(AgentThreads.Debug);
    }

    [Fact]
    public void Says_its_version_and_api_version()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+$", AgentInfo.Version);
        Assert.Equal(AgentInfo.Version, typeof(AgentProgram).Assembly.GetName().Version?.ToString(3));
        Assert.Equal(("1.47", "1.24"), (AgentInfo.ApiVersion, AgentInfo.MinApiVersion));
        Assert.Contains(AgentInfo.Version, HttpResponse.Server);
        Assert.Equal("Status", HttpResponse.Reason(299));
        Assert.Equal("Created", HttpResponse.Reason(201));
        Assert.NotNull(typeof(AgentProgram).GetMethod("Main", BindingFlags.Public | BindingFlags.Static));
    }
}
