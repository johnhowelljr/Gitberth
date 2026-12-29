using Gitberth.Apps;
using Gitberth.Diagnosis;

namespace Gitberth.Tests.Diagnosis;

/// <summary>The rules on what real tools wrote (RealFailures.txt): a made-up log only says what its author thinks they write.</summary>
public sealed class RealFailuresTests
{
    private const string BuildFailed = "The image build failed; the log above shows why. The running container wasn't touched.";

    /// <param name="Where">The step of the build that failed, or how the container ended.</param>
    /// <param name="Kits">BuildKit's own error for the step; null when a command failed.</param>
    /// <param name="Last">Its last line then.</param>
    private sealed record Case(string Name, string Where, IReadOnlyList<string> Wrote, string? Kits, string? Last, string Finding, string? Fix)
    {
        public bool Build => !Where.StartsWith("The new container ", StringComparison.Ordinal) && !Where.StartsWith("docker run failed", StringComparison.Ordinal);

        public DiagnosisFacts Facts(ImageBuilder by) => new()
        {
            Name = "shop", Key = "gb-shop", Error = Build ? BuildFailed : Where, Failed = true, WebPort = 8080, VolumePrefix = "gb-shop-", Builder = by,
            Log = LogText.OfDeploy(Build ? Building() : Started()),
        };

        private IEnumerable<string> Building()
        {
            const string Ran = "process \"/bin/sh -c x\" did not complete successfully: exit code: 1";
            yield return "12:00:05 ==> Building gitberth/shop:3f9c2a1";
            yield return "12:00:05 #1 [internal] load build definition from Dockerfile";
            if (Where.Length > 0) yield return $"12:00:06 #8 [3/4] {Where}";
            foreach (var line in Wrote) yield return "12:00:18 #8 1.234 " + line;
            if (Where.Length > 0) yield return "12:00:18 #8 ERROR: " + (Kits ?? Ran);
            yield return "12:00:18 ------";
            yield return "12:00:18 ERROR: failed to build: failed to solve: " + (Last ?? Ran);
        }

        private IEnumerable<string> Started() =>
        [
            "12:00:05 ==> Building gitberth/shop:3f9c2a1", "12:00:40 ==> Starting the new container", "12:00:40 docker run -d --name gb-shop -e PORT=8080 gitberth/shop:3f9c2a1",
            "12:00:44 ==> Last output from the new container:", .. Wrote.Select(l => "12:00:44   " + l), "12:00:45 ==> Starting the previous container again",
        ];
    }

    private static readonly Dictionary<string, Case> Cases = Read().ToDictionary(c => c.Name, StringComparer.Ordinal);

    private static IEnumerable<Case> Read()
    {
        var path = Path.Combine(HelpTests.RepoRoot, "tests", "Gitberth.Tests", "Diagnosis", "RealFailures.txt");
        foreach (var block in File.ReadAllText(path).Replace("\r\n", "\n").Split("\n\n").Skip(1))
        {
            var lines = block.Trim('\n').Split('\n');
            var end = lines[0].IndexOf(']');
            string? After(string mark) => lines.FirstOrDefault(l => l.StartsWith(mark, StringComparison.Ordinal))?[mark.Length..];
            yield return new Case(lines[0][1..end], lines[0][(end + 1)..].Trim(), [.. lines.Where(l => l.StartsWith("  ", StringComparison.Ordinal)).Select(l => l[2..])],
                After("! "), After("!! "), After("= ")!, After("+ "));
        }
    }

    public static TheoryData<string> Names => [.. Cases.Keys];

    [Fact]
    public void There_are_enough_of_them() => Assert.InRange(Cases.Count, 150, 1000);

    [Theory]
    [MemberData(nameof(Names))]
    public void Its_reason_is_found(string name)
    {
        var failure = Cases[name];

        // With a Dockerfile of the app's own, then as Gitberth builds it: one reason, and the fix only where it changes something.
        var own = Assert.Single(DiagnosisRules.Find(failure.Facts(ImageBuilder.Dockerfile)));
        Assert.Equal(failure.Finding, $"{own.Id}: {own.Title}");
        Assert.DoesNotContain(own.Fix?.Steps ?? [], s => s is FixStep.Install or FixStep.Node);

        var built = Assert.Single(DiagnosisRules.Find(failure.Facts(ImageBuilder.Gitberth)));
        Assert.Equal(own.Id, built.Id);
        Assert.Equal(failure.Fix, built.Fix is not { } fix ? null : fix.Steps.Count == 0 ? fix.Label : string.Join(" + ", fix.Steps));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Its_words_are_whole_sentences_for_every_kind_of_app(string name)
    {
        var failure = Cases[name];
        foreach (var by in Enum.GetValues<ImageBuilder>())
            foreach (var facts in (DiagnosisFacts[])[failure.Facts(by), failure.Facts(by) with { Uploaded = true }, failure.Facts(by) with { Past = true }, failure.Facts(by) with { Builds = false },
                failure.Facts(by) with { Builds = false, Deploys = false }, failure.Facts(by) with { OnServer = true, ReleaseCommand = "make tables" }])
                foreach (var finding in DiagnosisRules.Find(facts))
                {
                    Assert.Matches("[^.:,;]$", finding.Title);
                    foreach (var words in (string?[])[finding.What, finding.How, finding.Fix?.Does])
                        if (words is not null)
                        {
                            Assert.Matches(@"^[^\s].*[.]$", words);
                            Assert.DoesNotMatch(@"  |\.\.|\{\d|\(\)|,,| [.,]( |$)", words);
                        }
                    Assert.True(finding.Line is null or { Length: > 0 and <= LogText.MaxLine });
                    // Nobody commits or pushes what they uploaded.
                    if (facts.Uploaded) Assert.DoesNotMatch(@"\b(?:push|commit(?:ted)?)\b(?! (?:deploy|dev))", $"{finding.What} {finding.How}");
                    // Railpack has no Dockerfile either.
                    if (by == ImageBuilder.Railpack && (finding.Id is "no-git" or "native-build")) Assert.DoesNotContain("RUN ", finding.How);
                }
    }
}
