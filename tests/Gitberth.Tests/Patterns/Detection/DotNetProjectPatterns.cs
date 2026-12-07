namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Detection/DotNetProject.cs: whether a .NET project's name says it's tests, and its target frameworks.</summary>
public sealed class DotNetProjectPatterns : IPatternTable
{
    private const string Type = "Gitberth.Detection.DotNetProject";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A project file's name that ends in a test project's word after a dot, dash or underscore (Acme.Api.Tests,
        // Acme_UnitTest, Acme-Benchmarks), in any case.
        // Not reached: Match a character in the set [\-._].: its failure, as the search for a start stops only at a dot,
        // dash or underscore with four more characters after it.
        // Not reached: 1st capture group. > Match with 5 alternative expressions.: its check for no text left, for the same
        // reason.
        PatternCase.For(Type, "TestProjectName", "f458abf3")
            .Matches("Acme.Api.Tests", ("1", "Tests"))
            .Matches("Acme.Api.Test", ("1", "Test"))
            .Matches("Acme.UnitTests", ("1", "UnitTests"))
            .Matches("Acme_UnitTest", ("1", "UnitTest"))
            .Matches("Acme-IntegrationTests", ("1", "IntegrationTests"))
            .Matches("Acme.IntegrationTest", ("1", "IntegrationTest"))
            .Matches("Acme.Specs", ("1", "Specs"))
            .Matches("Acme.Spec", ("1", "Spec"))
            .Matches("Acme.Benchmarks", ("1", "Benchmarks"))
            .Matches("Acme.Benchmark", ("1", "Benchmark"))
            .Matches("acme.tests", ("1", "tests"))
            .Matches("acme.unittest", ("1", "unittest"))
            .Matches("acme_integrationtests", ("1", "integrationtests"))
            .Matches("acme-specs", ("1", "specs"))
            .Matches("acme.benchmarks", ("1", "benchmarks"))
            .Matches("ACME.UNITTESTS", ("1", "UNITTESTS"))
            .Matches("Acme.Tests.Unit.Tests", ("1", "Tests"))
            .Rejects("Acme.Api")
            .Rejects("AcmeTests")
            .Rejects("Tests")
            .Rejects("Acme.Tests.Helpers")
            .Rejects("Acme.Testing")
            .Rejects("Acme.Testss")
            .Rejects("Acme.Contest")
            .Rejects("Acme.Latest")
            .Rejects("Acme.Telemetry")
            .Rejects("Acme.Sentry")
            .Rejects("Acme.Rest")
            .Rejects("Acme.Unit")
            .Rejects("Acme.Integration")
            .Rejects("Acme.Bench")
            .Rejects("Acme.Spectre")
            .Rejects("Acme Tests")
            .Rejects("Acme.Tests ")
            .Rejects("")
            // $ lets one final newline through; it's a file's name.
            .Matches("Acme.Tests\n", ("1", "Tests"))
            // IgnoreCase lets the Kelvin sign (U+212A) stand for k: no project's name has one.
            .Matches("Acme.Benchmar\u212As", ("1", "Benchmar\u212As")),

        // A target framework from .NET 5 on (net8.0, net10.0-windows10.0.19041.0), lower-cased first: its major and minor
        // version, and its platform (windows makes it Windows-only).
        PatternCase.For(Type, "ModernTfm", "23abe399")
            .Matches("net8.0", ("1", "8"), ("2", "0"), ("3", null))
            .Matches("net10.0", ("1", "10"), ("2", "0"), ("3", null))
            .Matches("net8.0-windows", ("1", "8"), ("2", "0"), ("3", "windows"))
            .Matches("net10.0-windows10.0.19041.0", ("1", "10"), ("2", "0"), ("3", "windows"))
            .Matches("net9.0-android35.0", ("1", "9"), ("2", "0"), ("3", "android"))
            .Matches("net6.0-ios", ("1", "6"), ("2", "0"), ("3", "ios"))
            .Matches("net5.0-browser", ("1", "5"), ("2", "0"), ("3", "browser"))
            .Matches("net10.0-maccatalyst18.0", ("3", "maccatalyst"))
            .Rejects("netcoreapp3.1")
            .Rejects("netstandard2.0")
            .Rejects("net48")
            .Rejects("net472")
            .Rejects("net40-client")
            .Rejects("net8")
            .Rejects("net8.")
            .Rejects("net8.x")
            .Rejects("net.0")
            .Rejects("net8.0.1")
            .Rejects("net10.10.1")
            .Rejects("net8.0-")
            .Rejects("net8.0windows")
            .Rejects("net8.0-7")
            .Rejects("net8.0-windows10.0-x")
            .Rejects("net8.0-windows²")
            .Rejects("dotnet8.0")
            .Rejects("")
            // Capitals don't reach it: each framework is lower-cased first.
            .Rejects("Net8.0")
            .Rejects("net8.0-Windows")
            // $ lets one final newline through; each framework is trimmed first.
            .Matches("net8.0\n", ("1", "8"))
            .Matches("net99.0", ("1", "99"), ("2", "0"))
            // The major goes to int.Parse: ASCII digits only, two at most, from 5.
            .Rejects("net100.0")
            .Rejects("net99999999999.0")
            .Rejects("net05.0")
            .Rejects("net٨.٠")
            .Rejects("net8.0-windows10.0٥")
            // Below 5 it's .NET Framework's dotted form (FrameworkTfm's): net4.8 is .NET Framework 4.8.
            .Rejects("net4.8")
            .Rejects("net4.7.2"),

        // A .NET Core target framework (netcoreapp3.1): its major and minor version.
        PatternCase.For(Type, "CoreTfm", "42790b35")
            .Matches("netcoreapp3.1", ("1", "3"), ("2", "1"))
            .Matches("netcoreapp2.1", ("1", "2"), ("2", "1"))
            .Matches("netcoreapp1.0", ("1", "1"), ("2", "0"))
            .Matches("netcoreapp10.12", ("1", "10"), ("2", "12"))
            .Rejects("netcoreapp3")
            .Rejects("netcoreapp3.")
            .Rejects("netcoreapp.1")
            .Rejects("netcoreapp.10")
            .Rejects("netcoreapp100")
            .Rejects("netcoreapp3,1")
            .Rejects("netcoreapp3.1.0")
            .Rejects("netcoreapp3.x")
            .Rejects("netcoreapp3.1 ")
            .Rejects("netcore3.1")
            .Rejects("net8.0")
            .Rejects("NETCOREAPP3.1")
            // The major goes to int.Parse: ASCII digits only, two at most.
            .Rejects("netcoreapp100.0")
            .Rejects("netcoreapp٣.١")
            .Rejects("")
            // $ lets one final newline through; each framework is trimmed first.
            .Matches("netcoreapp3.1\n", ("1", "3"), ("2", "1")),

        // A .NET Framework target framework (net48, net472, or dotted as NuGet also reads them: net4.8, net4.7.2):
        // Windows-only.
        // Not reached: Match with 2 alternative expressions. > Branch 1 > Unable to match the remainder of the expression after
        // exhausting the loop.: the dotted parts' loop is atomic, so only a failed pass, its count raised to 1 or more, gets there.
        PatternCase.For(Type, "FrameworkTfm", "92ef4906")
            .Matches("net48")
            .Matches("net472")
            .Matches("net20")
            .Matches("net35")
            .Matches("net461")
            .Rejects("net4")
            .Rejects("net4721")
            .Matches("net4.8")
            .Matches("net4.7.2")
            .Matches("net4.8.1")
            .Matches("net3.5")
            .Rejects("net4.")
            .Rejects("net4.8.")
            .Rejects("net4.10")
            .Rejects("net4.8.1.1")
            .Rejects("net5.0")
            .Rejects("net8.0")
            .Rejects("netstandard2.0")
            .Rejects("dotnet48")
            .Rejects("net48-windows")
            .Rejects("NET48")
            .Rejects("")
            // $ lets one final newline through; each framework is trimmed first.
            .Matches("net48\n"),
    ];
}
