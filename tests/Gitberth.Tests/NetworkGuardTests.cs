using Gitberth.Docker;

namespace Gitberth.Tests;

/// <summary>
/// The network guard's tests run alone, after every test that runs side by side (xUnit runs the collections that turn
/// parallelization off once the others are done), so the first one sees every request the suite sent.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AfterTheOthers
{
    public const string Name = "After the others";
}

/// <summary>
/// No unit test reaches a real host (NetworkGuard): the suite fails when one tried, saying where it was going; and the
/// guard holds: git over https and an HttpClient reach only the trap, and git over ssh is refused.
/// </summary>
[Collection(AfterTheOthers.Name)]
public sealed class NetworkGuardTests
{
    [Fact]
    public void No_test_reached_a_real_host() =>
        Assert.True(NetworkGuard.Attempts.Count == 0,
            "Unit tests tried to reach real hosts (the network guard refused them): " + NetworkGuard.Described() +
            ". Give each such test a stand-in: a GitClient with a Runner, an HttpClient on FakeHttp.");

    [Fact]
    public async Task Git_and_an_HttpClient_reach_only_the_trap_and_git_over_ssh_is_refused()
    {
        // git as GitClient starts it (this process's environment): over https, through the trap, which refuses.
        var https = await ProcessRunner.RunAsync("git", ["-c", "credential.helper=", "ls-remote", $"https://code.{NetworkGuard.ProbeDomain}/acme/web.git"],
            new ProcessOptions { Environment = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" } });
        Assert.NotEqual(0, https.ExitCode);
        Assert.Contains("403", https.StdErr);
        Assert.Contains($"CONNECT code.{NetworkGuard.ProbeDomain}:443", NetworkGuard.Probes);

        // Over ssh, which no proxy covers: git refuses it itself.
        var ssh = await ProcessRunner.RunAsync("git", ["ls-remote", $"ssh://git@code.{NetworkGuard.ProbeDomain}/acme/web.git"]);
        Assert.NotEqual(0, ssh.ExitCode);
        Assert.Contains("transport 'ssh' not allowed", ssh.StdErr);

        // An HttpClient with its usual handler: the trap's refusal, over https and plain http alike.
        using var http = new HttpClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://api.{NetworkGuard.ProbeDomain}/repos/acme/web"));
        Assert.Contains($"CONNECT api.{NetworkGuard.ProbeDomain}:443", NetworkGuard.Probes);
        using var plain = await http.GetAsync($"http://hooks.{NetworkGuard.ProbeDomain}/ping");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, plain.StatusCode);
        Assert.Contains("never reach a real host", await plain.Content.ReadAsStringAsync());
        Assert.Contains($"GET hooks.{NetworkGuard.ProbeDomain}", NetworkGuard.Probes);
    }
}
