using System.Globalization;
using Gitberth.Databases;
using Gitberth.ImageResizing;

namespace Gitberth.Tests;

/// <summary>
/// Gitberth's helper containers each get a share of the host's CPUs, never all of them: a helper every app shares, kept
/// busy by one of them, never takes the cores the others run on (the security review of phase A, 2026-12-20).
/// </summary>
public sealed class HelperCpusTests
{
    private static string? Cpus(List<string> args) => args.IndexOf("--cpus") is var at and >= 0 ? args[at + 1] : null;

    // What a helper asks for, as docker run takes it: never more than this host has, which Docker refuses.
    private static string Share(double cpus) => Math.Min(cpus, Environment.ProcessorCount).ToString("0.##", CultureInfo.InvariantCulture);

    [Fact]
    public void Each_helper_every_app_shares_runs_on_a_share_of_the_cpus()
    {
        var made = DateTimeOffset.UnixEpoch;
        Assert.Equal(Share(1), Cpus(ImageResizer.FrontRunArgs("gitberth", "sha256:abc", made, [], [])));
        Assert.Equal(Share(2), Cpus(ImageResizer.ProcessorRunArgs("gitberth", made, [])));
        Assert.Equal(Share(1), Cpus(KvStandIn.RunArgs("gitberth", "sha256:abc", "/data/kv", made, [], [])));
        Assert.Equal(Share(1), Cpus(NeonStandIn.RunArgs("gitberth", "db", "gitberth-postgres:5432", "sha256:abc", made, made, [], [])));
        Assert.Equal(Share(2), Cpus(StorageServer.RunArgs("gitberth", 9000, "", [])));
    }
}
