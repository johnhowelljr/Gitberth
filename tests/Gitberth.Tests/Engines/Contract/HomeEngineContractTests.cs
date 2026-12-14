using Gitberth.Docker;
using Gitberth.Engines;

namespace Gitberth.Tests.Engines.Contract;

/// <summary>
/// The engine contract against the home engine at GITBERTH_CONTRACT_ENDPOINT, Docker or Podman (which serves Docker's API):
/// the engine as Gitberth makes it, over DockerApi, the docker CLI (sent to the same engine, whatever DOCKER_HOST says; it
/// must be on the PATH) and DockerEngine. GITBERTH_CONTRACT_KIND says which it is (docker, the default, or podman), so its
/// kind is checked too.
/// </summary>
public sealed class HomeEngineContractTests(HomeEngineContractTests.Rig rig) : EngineContractTests(rig), IClassFixture<HomeEngineContractTests.Rig>, IContractClass
{
    /// <summary>The variable that says which engine the endpoint is: docker (the default) or podman.</summary>
    public const string KindVariable = "GITBERTH_CONTRACT_KIND";

    /// <summary>Runs only when GITBERTH_CONTRACT_ENDPOINT names the engine.</summary>
    public static string? NotRun => ContractFactAttribute.Endpoint is null
        ? $"Runs the engine contract against a real engine: set {ContractFactAttribute.Variable} (such as unix:///var/run/docker.sock) to run it."
        : null;

    /// <summary>What the home engine of the kind GITBERTH_CONTRACT_KIND names can do.</summary>
    public static EngineCan Can => HomeEngine.CanOf(KindOf(Environment.GetEnvironmentVariable(KindVariable)));

    protected override EngineKind Kind => KindOf(Environment.GetEnvironmentVariable(KindVariable));

    /// <summary>The kind <see cref="KindVariable"/> names: Podman for "podman" (any case), else Docker.</summary>
    internal static EngineKind KindOf(string? value) =>
        string.Equals(value?.Trim(), "podman", StringComparison.OrdinalIgnoreCase) ? EngineKind.Podman : EngineKind.Docker;

    /// <summary>The engine at the endpoint, made once for the class.</summary>
    public sealed class Rig : ContractEngine
    {
        private DockerApi? _api;

        protected override Task<IEngine> MakeAsync(string endpoint)
        {
            var options = new GitberthOptions { DataDir = Path.GetTempPath(), DockerHost = endpoint };
            _api = new DockerApi(options);
            var cli = new DockerCli(options) { Runner = (args, process, ct) => RunAsync(options.DockerPath, endpoint, args, process, ct) };
            return Task.FromResult<IEngine>(new HomeEngine(_api, cli, new DockerEngine(_api)));
        }

        protected override void Release() => _api?.Dispose();

        // A docker command, at the endpoint.
        private static async Task<ProcessResult> RunAsync(string docker, string endpoint, IReadOnlyList<string> args, ProcessOptions? process, CancellationToken ct)
        {
            try
            {
                return await ProcessRunner.RunAsync(docker, ["--host", endpoint, .. args], process, ct);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return new ProcessResult(-1, "", $"The docker CLI wasn't found ('{docker}').");
            }
        }
    }
}
