namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Engines/Proxmox/ProxmoxEngine.cs: a server's Proxmox VE version, read for whether it makes app containers.</summary>
public sealed class ProxmoxEnginePatterns : IPatternTable
{
    private const string Type = "Gitberth.Engines.Proxmox.ProxmoxEngine";

    public static IEnumerable<PatternCase> Cases =>
    [
        // The first two numbers of GET /version's "version" ("9.3.1"): 9.1 and later make a container from an image.
        PatternCase.For(Type, "VersionNumber", "dd57d99d")
            .Matches("9.3.1", ("0", "9.3"), ("1", "9"), ("2", "3"))
            .Matches("8.4.14", ("1", "8"), ("2", "4"))
            .Matches("10.0", ("1", "10"), ("2", "0"))
            .Matches("9.1-beta1", ("0", "9.1"), ("1", "9"), ("2", "1"))
            .Matches("9.12", ("1", "9"), ("2", "12"))
            .Rejects("9")
            .Rejects("9.")
            .Rejects("9-1")
            .Rejects("v9.1.0")
            .Rejects(" 9.1")
            .Rejects(".9.1")
            .Rejects("pve-manager/9.3.1")
            .Rejects(""),
    ];
}
