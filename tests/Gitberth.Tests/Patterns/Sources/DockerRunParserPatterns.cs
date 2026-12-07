namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Sources/DockerRunParser.cs: the values of a pasted docker run command or Compose service: sizes, times, volumes, image IDs.</summary>
public sealed class DockerRunParserPatterns : IPatternTable
{
    private const string Type = "Gitberth.Sources.DockerRunParser";

    private const string Hex64 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A size as Docker reads it (--memory 512m, --shm-size 1g, mem_limit: 1.5GB, 64MiB, 1048576): a number, a space or
        // none, a unit letter (powers of 1024; b or none for bytes), then B or iB or neither.
        PatternCase.For(Type, "SizePattern", "4bc4a0bb")
            .Matches("512m", ("1", "512"), ("2", "m"))
            .Matches("1g", ("1", "1"), ("2", "g"))
            .Matches("1.5GB", ("1", "1.5"), ("2", "G"))
            .Matches("64MiB", ("1", "64"), ("2", "M"))
            .Matches("2KiB", ("1", "2"), ("2", "K"))
            .Matches("8 gib", ("1", "8"), ("2", "g"))
            .Matches("512 MB", ("1", "512"), ("2", "M"))
            .Matches("1048576", ("1", "1048576"), ("2", ""))
            .Matches("2.5", ("1", "2.5"), ("2", ""))
            .Matches("100k", ("2", "k"))
            .Matches("100kb", ("2", "k"))
            .Matches("2t", ("2", "t"))
            .Matches("2T", ("2", "T"))
            .Matches("1p", ("2", "p"))
            .Matches("1P", ("2", "P"))
            .Matches("100b", ("1", "100"), ("2", "b"))
            .Matches("100B", ("2", "B"))
            .Rejects("512mm")
            .Rejects("1gi")
            .Rejects("1i")
            .Rejects("1x")
            .Rejects("1e3")
            .Rejects("1.5.5g")
            .Rejects("1.25 GBs")
            .Rejects("1.g")
            .Rejects(".5g")
            .Rejects("1,5g")
            .Rejects("-1g")
            .Rejects("1  g")
            .Rejects(" 1g")
            .Rejects("1g ")
            .Rejects("g")
            .Rejects("")
            // ASCII digits only.
            .Rejects("٥g")
            // iB alone, or a second b, reads as bytes: Docker reads "1ib" so too, and nobody writes either.
            .Matches("1ib", ("1", "1"), ("2", ""))
            .Matches("1bb", ("1", "1"), ("2", "b"))
            // $ lets one final newline through; ParseBytes trims the value first.
            .Matches("1g\n", ("1", "1"), ("2", "g")),

        // One number and unit of a Go duration as Docker and Compose take them (--health-interval 30s, 1m30s, 500ms):
        // ParseDuration takes the text only when the parts cover all of it.
        PatternCase.For(Type, "DurationPart", "87980559")
            .FindsAll("1m30s", "1m", "30s")
            .FindsAll("1h30m", "1h", "30m")
            .FindsAll("2s300us", "2s", "300us")
            .Matches("30s", ("1", "30"), ("2", "s"))
            .Matches("500ms", ("1", "500"), ("2", "ms"))
            .Matches("1.5h", ("1", "1.5"), ("2", "h"))
            .Matches("100ns", ("1", "100"), ("2", "ns"))
            .Matches("250us", ("1", "250"), ("2", "us"))
            .Matches("250µs", ("1", "250"), ("2", "µs"))
            .Matches("10m", ("1", "10"), ("2", "m"))
            // What's around and between the parts is ParseDuration's to refuse.
            .FindsAll("1m 30s", "1m", "30s")
            .FindsAll("-5s", "5s")
            .FindsAll("1.5.5s", "5.5s")
            .FindsAll("5mh", "5m")
            .Rejects("30")
            .Rejects("1.5")
            .Rejects("30 s")
            .Rejects("1d")
            .Rejects("5.m")
            .Rejects("5nx")
            .Rejects("5ux")
            .Rejects("5µx")
            .Rejects("s")
            .Rejects("")
            // ASCII digits only.
            .Rejects("٥s")
            // The Greek mu (U+03BC) Go's parser also reads isn't: a health check timed in microseconds isn't a real setting.
            .Rejects("5\u03BCs"),

        // A named volume's short name, as Docker allows it (Gitberth names it gb-<app>-<name>): a letter or digit, then
        // letters, digits, _ . and -.
        PatternCase.For(Type, "VolumeNamePattern", "45a54cd6")
            .Matches("data")
            .Matches("pg_data")
            .Matches("app.cache-2")
            .Matches("Data")
            .Matches("9lives")
            .Matches("x")
            .Rejects("_data")
            .Rejects("-data")
            .Rejects(".data")
            .Rejects("my data")
            .Rejects("data/sub")
            .Rejects("data:ro")
            .Rejects("data!")
            .Rejects("dáta")
            .Rejects("$HOME")
            .Rejects("")
            // $ lets one final newline through: the words of a pasted command, or a Compose file's volume, don't end in one.
            .Matches("data\n")
            .Rejects("data\n\n"),

        // An image's ID instead of its name (sha256:<64 hex digits>, or the 12 docker images shows): only lower-case hex.
        // Not reached: The loop iteration failed. Put state back to the way it was before the iteration.: its way back past
        // the optional sha256:, as a failure after it ends the match outright (the hex digits are taken atomically).
        // Not reached: Unable to match the remainder of the expression after exhausting the loop.: the same way back.
        PatternCase.For(Type, "LocalId", "6c596a20")
            .Matches("sha256:" + Hex64)
            .Matches(Hex64)
            .Matches("4a6d3c5b2e1f")
            .Matches("sha256:4a6d3c5b2e1f")
            .Rejects("4a6d3c5b2e1")
            .Rejects("sha256:4a6d3c5b2e1")
            .Rejects(Hex64 + "0")
            .Rejects("sha256:" + Hex64 + "0")
            .Rejects("4a6d3c5b2e1g")
            .Rejects("4A6D3C5B2E1F")
            .Rejects("SHA256:" + Hex64)
            .Rejects("sha512:" + Hex64)
            .Rejects("sha256" + Hex64)
            .Rejects("sha256:sha256:" + Hex64)
            .Rejects("sha256:")
            .Rejects("nginx:1.27")
            .Rejects("")
            // $ lets one final newline through: the words of a pasted command don't end in one.
            .Matches("4a6d3c5b2e1f\n")
            .Rejects("4a6d3c5b2e1f\n\n"),

        // What isn't a volume name's character, in a mount path's last part (lower-cased first): Segment makes each run a dash.
        // Not reached: Search until we can't find a valid starting position, we find a match, or we reach the end of the
        // input.: its step past a start that doesn't match, as every start the search finds is a character the match takes.
        PatternCase.For(Type, "NameJunk", "9810988a")
            .Matches("my data", ("0", " "))
            .FindsAll("my  data!!", "  ", "!!")
            .FindsAll("app@2x (old)", "@", " (", ")")
            .FindsAll("日本語", "日本語")
            .FindsAll("postgresql")
            .Rejects("pg_data-1.0")
            .Rejects("var-lib_data.1")
            .Rejects("")
            // Capitals count as junk: Segment lower-cases the name first.
            .FindsAll("Data", "D"),
    ];
}
