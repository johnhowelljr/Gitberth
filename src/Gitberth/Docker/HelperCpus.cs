using System.Globalization;

namespace Gitberth.Docker;

/// <summary>
/// The CPUs one of Gitberth's helper containers may use (docker run --cpus): a share, so a helper every app shares (the
/// image front, imgproxy, the KV stand-in…), kept busy by one of them, never takes every core the host's apps run on (the
/// security review of phase A, 2026-12-20). Never more than the host has, which Docker refuses.
/// </summary>
public static class HelperCpus
{
    /// <summary><paramref name="cpus"/>, or every CPU this host has when it has fewer, as docker run's --cpus takes it.</summary>
    public static string Of(double cpus) => Math.Min(cpus, Math.Max(1, Environment.ProcessorCount)).ToString("0.##", CultureInfo.InvariantCulture);
}
