using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Railpack;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

public sealed partial class RailpackPipelineTests
{
    [Fact]
    public async Task A_config_file_a_build_time_value_names_is_written_first_in_each_step_that_runs_a_command()
    {
        // NODE_EXTRA_CA_CERTS for the build, naming the app's config file (as the Neon stand-in sets them): Railpack's steps
        // see values only as variables, so the file goes in as a step's own, written before its commands.
        const string ca = "-----BEGIN CERTIFICATE-----\nMIIBmade-up-not-a-real-certificate\n-----END CERTIFICATE-----";
        var files = new Workbench.ConfigFiles(_db, _protector, new SelfContainer(new DockerCli(_options), _options, NullLogger<SelfContainer>.Instance) { DataHostDir = _options.DataDir },
            _options, NullLogger<Workbench.ConfigFiles>.Instance);
        var app = await AppAsync(change: a => a.EnvVars.Add(new EnvVar { Key = "NODE_EXTRA_CA_CERTS", ProtectedValue = _protector.Protect("/etc/gitberth/neon-ca.pem"), BuildTime = true }));
        Assert.True((await files.SaveAsync("gb-shop", null, new Workbench.ConfigFileInput("/etc/gitberth/neon-ca.pem", ca, false, "0644", null))).Ok);

        var (dep, _, log) = await DeployAsync(app, pipeline: Pipeline(configFiles: files));

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Contains("There while it builds too, as build-time values name it: /etc/gitberth/neon-ca.pem.", log, StringComparison.Ordinal);
        var built = _docker.Builds.Single();
        var steps = RailpackPlanFile.Parse(built.Plan)!["steps"]!.AsArray().OfType<JsonObject>().ToDictionary(s => s["name"]!.GetValue<string>());
        Assert.Equal("""{"path":"/etc/gitberth/neon-ca.pem","name":"gitberth-file-0","mode":420}""", steps["build"]["commands"]![0]!.ToJsonString());
        Assert.Equal("chmod +x start.sh", steps["build"]["commands"]![1]!["cmd"]!.GetValue<string>());
        Assert.Equal(ca, steps["build"]["assets"]!["gitberth-file-0"]!.GetValue<string>());
        // mise's step runs nothing of its own: nothing is added to it.
        Assert.Null(steps["packages:mise"]["assets"]);
        // The value itself reaches the steps as the others do: a BuildKit secret from the CLI's environment.
        Assert.Contains(built.Args, a => a.StartsWith("id=NODE_EXTRA_CA_CERTS,env=GITBERTH_SECRET_", StringComparison.Ordinal));
        Assert.DoesNotContain(built.Args, a => a.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal));
    }
}
