namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Help/HelpMedia.cs: the size an SVG of the docs gives in its &lt;svg&gt; tag (width and height, else its viewBox).</summary>
public sealed class HelpMediaPatterns : IPatternTable
{
    private const string Type = "Gitberth.Help.HelpMedia";

    private const string Root = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"640\" height=\"360\" viewBox=\"0 0 640 360\">";

    private static readonly string Picture = string.Join("\n",
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>",
        "<!-- The apps list -->",
        Root,
        "  <rect width=\"640\" height=\"360\" fill=\"#fff\"/>",
        "  <g stroke-width=\"2\"><circle cx=\"20\" cy=\"20\" r=\"8\"/></g>",
        "</svg>",
        "");

    public static IEnumerable<PatternCase> Cases =>
    [
        // The picture's opening <svg …> tag, wherever it starts in the file: the size attributes are read from it alone.
        PatternCase.For(Type, "SvgTag", "26d55d8c")
            .Matches(Picture, ("0", Root))
            .Matches("<svg>", ("0", "<svg>"))
            .Matches("<svg/>", ("0", "<svg/>"))
            .Matches("<SVG Width=\"10\">", ("0", "<SVG Width=\"10\">"))
            .Matches("<svg\n  width=\"24\"\n  height=\"24\"\n>", ("0", "<svg\n  width=\"24\"\n  height=\"24\"\n>"))
            .FindsAll("<svg width=\"2\"><svg width=\"1\"/></svg>", "<svg width=\"2\">", "<svg width=\"1\"/>")
            .Rejects("<svgx width=\"1\">")
            .Rejects("<xvg width=\"1\">")
            .Rejects("<svg width=\"1\"")
            .Rejects("<svg")
            .Rejects("< svg>")
            .Rejects("<sv>")
            .Rejects("svg>")
            .Rejects("<g><rect width=\"1\"/></g>")
            .Rejects("")
            // A > inside an attribute's value ends the tag early: the docs' own pictures, all it reads, have none.
            .Matches("<svg data-x=\"a>b\" width=\"1\">", ("0", "<svg data-x=\"a>")),

        // The tag's width="…" or width='…', spaces around = allowed; PixelSize then reads the value.
        PatternCase.For(Type, "WidthAttribute", "f4f0d24d")
            .Matches(Root, ("1", "640"))
            .Matches("<svg width='24px' height='24px'>", ("1", "24px"))
            .Matches("<svg\n  width = \"100%\"\n>", ("1", "100%"))
            .Matches("<svg WIDTH=\"10\">", ("1", "10"))
            .Matches("<svg width=\"\">", ("1", ""))
            .Matches("<svg stroke-width=\"2\" width=\"3\">", ("1", "3"))
            .Rejects("<svg stroke-width=\"2\">")
            .Rejects("<svgwidth=\"10\">")
            .Rejects("<svg widths=\"10\">")
            .Rejects("<svg width=10>")
            .Rejects("<svg width=\"10>")
            .Rejects("<svg width>")
            .Rejects("<svg height=\"10\">")
            .Rejects("")
            // The quotes needn't pair up: the docs' own pictures, all it reads, pair theirs.
            .Matches("<svg width=\"10'>", ("1", "10")),

        // The tag's height, read as WidthAttribute reads the width.
        PatternCase.For(Type, "HeightAttribute", "94274587")
            .Matches(Root, ("1", "360"))
            .Matches("<svg height='1.5em'>", ("1", "1.5em"))
            .Matches("<svg\theight\t=\t\"48\">", ("1", "48"))
            .Matches("<svg HEIGHT=\"7\">", ("1", "7"))
            .Matches("<svg height=''>", ("1", ""))
            .Matches("<svg line-height=\"2\" height=\"3\">", ("1", "3"))
            .Rejects("<svg line-height=\"2\">")
            .Rejects("<svgheight=\"24\">")
            .Rejects("<svg heights=\"1\">")
            .Rejects("<svg height=24>")
            .Rejects("<svg height=\"24>")
            .Rejects("<svg width=\"24\">")
            .Rejects("")
            // The quotes needn't pair up, as with the width.
            .Matches("<svg height='5\">", ("1", "5")),

        // The tag's viewBox ("min-x min-y width height"), the size of a picture without width and height.
        PatternCase.For(Type, "ViewBoxAttribute", "8f5916c2")
            .Matches(Root, ("1", "0 0 640 360"))
            .Matches("<svg viewbox='0,0,24,24'>", ("1", "0,0,24,24"))
            .Matches("<svg\n  viewBox = \" 0 0 100 50 \"\n>", ("1", " 0 0 100 50 "))
            .Matches("<svg VIEWBOX=\"\">", ("1", ""))
            .Rejects("<svg view-box=\"0 0 1 1\">")
            .Rejects("<svg data-viewBox=\"0 0 1 1\">")
            .Rejects("<svgviewBox=\"0 0 1 1\">")
            .Rejects("<svg viewBoxes=\"0 0 1 1\">")
            .Rejects("<svg viewBox=0>")
            .Rejects("<svg viewBox=\"0 0 1 1>")
            .Rejects("")
            // The quotes needn't pair up, as with the width.
            .Matches("<svg viewBox=\"0 0 8 8'>", ("1", "0 0 8 8")),

        // A width or height in pixels: a number, a fraction allowed, with px or no unit. 100%, 2em and the like give no size.
        PatternCase.For(Type, "PixelSize", "c44a8d3e")
            .Matches("640", ("1", "640"), ("2", null))
            .Matches("24px", ("1", "24"), ("2", "px"))
            .Matches("1.5", ("1", "1.5"), ("2", null))
            .Matches("10.25px", ("1", "10.25"), ("2", "px"))
            .Matches("0", ("1", "0"), ("2", null))
            .Rejects("100%")
            .Rejects("1.5em")
            .Rejects("1.25em")
            .Rejects("24PX")
            .Rejects("24 px")
            .Rejects("24pxx")
            .Rejects("24pxpx")
            .Rejects("1.5.5")
            .Rejects("24p")
            .Rejects(".5")
            .Rejects("5.")
            .Rejects("5.px")
            .Rejects("-5")
            .Rejects("px")
            .Rejects("")
            // $ lets one final newline through: the value is trimmed first.
            .Matches("24px\n", ("1", "24"), ("2", "px"))
            .Rejects("24px\n\n")
            // ASCII digits only: double.Parse takes no other.
            .Rejects("٢٤"),
    ];
}
