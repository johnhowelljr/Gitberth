using System.Buffers.Binary;
using System.Text;
using Gitberth.Help;

namespace Gitberth.Tests;

/// <summary>
/// What HelpTests and TipTests left: a GIF's and a WebP's (lossless and lossy) size from their headers, and the files that
/// say none; a help.yaml that isn't one mapping, isn't YAML, or whose sections and routes aren't mappings or have keys Help
/// doesn't know; a tips file that isn't one mapping, a tip that isn't one, and a "more" that isn't a page; a link to a
/// picture, a plain quote, an Important callout, raw HTML (a block and inline) shown as text, a heading with a combining
/// mark; a search whose words are on one page but no one passage of it; and what Gitberth does at start with problems in
/// its help or tips (none ship): a Development Gitberth stops, a release logs each one.
/// </summary>
public sealed class HelpLeftoversTests
{
    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    [Fact]
    public void Problems_with_the_help_stop_a_development_gitberth_and_are_logged_by_a_release()
    {
        var log = new LogLines<HelpLeftoversTests>();
        HelpProblems.Report([], development: true, log);
        Assert.Empty(log.All);

        var stop = Assert.Throws<InvalidOperationException>(() => HelpProblems.Report(["docs/a.md has no title.", "docs/help.yaml is missing."], development: true, log));
        Assert.Equal("The help or the tips have problems:\ndocs/a.md has no title.\ndocs/help.yaml is missing.", stop.Message);
        Assert.Empty(log.All);

        HelpProblems.Report(["docs/a.md has no title.", "docs/help.yaml is missing."], development: false, log);
        Assert.Equal(["Warning: Help: docs/a.md has no title.", "Warning: Help: docs/help.yaml is missing."], log.All);
    }

    // A WebP of 30 bytes: RIFF, its size, WEBP, then the first chunk's name and what follows it.
    private static byte[] WebP(string chunk, Action<byte[]> fill)
    {
        var b = new byte[30];
        Ascii("RIFF").CopyTo(b, 0);
        Ascii("WEBP").CopyTo(b, 8);
        Ascii(chunk).CopyTo(b, 12);
        fill(b);
        return b;
    }

    [Fact]
    public void Gif_and_webp_pictures_say_their_size_and_one_whose_header_says_none_has_none()
    {
        var gif = new byte[10];
        Ascii("GIF89a").CopyTo(gif, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(6), 480);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(8), 270);
        Assert.Equal((480, 270), HelpMedia.SizeOf("image/gif", gif));

        // Lossless: 14 bits each, less one, after the 0x2f signature.
        var lossless = WebP("VP8L", b =>
        {
            b[20] = 0x2f;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(21), 99u | (49u << 14));
        });
        Assert.Equal((100, 50), HelpMedia.SizeOf("image/webp", lossless));
        // Lossy: after its key frame's start code.
        var lossy = WebP("VP8 ", b =>
        {
            (b[23], b[24], b[25]) = (0x9d, 0x01, 0x2a);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(26), 320);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(28), 240);
        });
        Assert.Equal((320, 240), HelpMedia.SizeOf("image/webp", lossy));

        Assert.Equal((null, null), HelpMedia.SizeOf("image/webp", WebP("ALPH", _ => { })));
        Assert.Equal((null, null), HelpMedia.SizeOf("image/svg+xml", Encoding.UTF8.GetBytes("<svg viewBox=\"0 0 0 10\"></svg>")));
        Assert.Equal((null, null), HelpMedia.SizeOf("image/gif", Ascii("GIF8")));
    }

    [Fact]
    public void A_help_yaml_that_isnt_one_mapping_or_valid_yaml_or_whose_entries_arent_mappings_says_so()
    {
        Assert.Equal(["help.yaml isn't one YAML mapping."], HelpManifest.Parse("- a\n- b\n").Problems);
        Assert.StartsWith("help.yaml isn't valid YAML: ", Assert.Single(HelpManifest.Parse("sections: [a, b\n").Problems), StringComparison.Ordinal);

        var manifest = HelpManifest.Parse("""
            sections:
              - just a page
              - title: All
                pages: [a]
                colour: blue
            routes:
              - /apps
              - route: /apps/**
                page: a
            """);
        Assert.Equal(
        [
            "Each of help.yaml's sections is a mapping (title, pages).",
            "In help.yaml, a section has a key Help doesn't know: colour.",
            "Each of help.yaml's routes is a mapping (route, page).",
        ], manifest.Problems);
        Assert.Equal(new HelpLink("a"), manifest.ForPath("apps/x"));
    }

    [Fact]
    public void A_tips_file_that_isnt_one_mapping_a_tip_that_isnt_one_and_a_more_that_isnt_a_page_are_problems()
    {
        static (string, byte[]) Yaml(string area, string text) => ($"{area}.yaml", Encoding.UTF8.GetBytes(text));
        var tips = new TipCatalog(
        [
            Yaml("list", "- one\n- two\n"),
            Yaml("odd", """
                odd.plain: just words
                odd.more:
                  title: More
                  text: Its more has a space in it.
                  more: guides networking
                """),
        ]);

        var problems = tips.Check(HelpDocs.Bundled);

        Assert.Contains("list.yaml: it isn't one YAML mapping of keys to tips.", problems);
        Assert.Contains("odd.yaml: odd.plain: a tip is a mapping: title, text, and optionally default, example and more.", problems);
        Assert.Contains("odd.yaml: odd.more: its more is a help page's id, optionally with #heading (guides/networking#own-lan-addresses).", problems);
    }

    // One page rendered as the docs are, with a picture it links to.
    private static HelpDoc Render(string markdown)
    {
        var picture = HelpMedia.From("images/a.png", PngHeader())!;
        var links = new HelpLinks(new HashSet<string> { "README", "page" }, new Dictionary<string, HelpMedia> { [picture.Path] = picture }, "1.0.0-test");
        return HelpMarkdown.Render("page.md", markdown, links);
    }

    private static byte[] PngHeader()
    {
        var png = new byte[24];
        new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(png, 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 64);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 32);
        return png;
    }

    [Fact]
    public void A_link_to_a_picture_a_plain_quote_an_important_callout_raw_html_and_a_combining_mark_render_as_github_would()
    {
        var doc = Render("""
            # Page

            See [the picture](images/a.png) on its own.

            > A plain quote, with no label.

            > [!IMPORTANT]
            > Read this first.

            <div class="x">raw block</div>

            Some <b>bold</b> words.

            ## Café au lait
            """.Replace("\\u0301", "́", StringComparison.Ordinal));

        Assert.Matches(@"<a href=""help-media/images/a\.png\?v=[^""]+"" target=""_blank"">the picture</a>", doc.Html);
        Assert.Contains("<blockquote>\n<p>A plain quote, with no label.</p>\n</blockquote>", doc.Html, StringComparison.Ordinal);
        Assert.Contains("gb-callout--important", doc.Html, StringComparison.Ordinal);
        Assert.Contains("M20 2H4c-1.1 0-1.99.9-1.99 2L2 22l4-4h14", doc.Html, StringComparison.Ordinal);
        Assert.Contains("<p>&lt;div class=&quot;x&quot;&gt;raw block&lt;/div&gt;", doc.Html, StringComparison.Ordinal);
        Assert.Contains("Some &lt;b&gt;bold&lt;/b&gt; words.", doc.Html, StringComparison.Ordinal);
        Assert.Equal("café-au-lait", Assert.Single(doc.Headings).Id);
    }

    [Fact]
    public void Words_found_on_one_page_but_in_no_one_passage_of_it_find_the_page_at_its_first_word()
    {
        static (string, byte[]) File(string path, string text) => (path, Encoding.UTF8.GetBytes(text));
        var docs = new HelpDocs(
        [
            File("guides/tunnel.md", "# Tunnel\n\nThe alpha of it.\n\n## Later\n\nThe beta of it.\n"),
            File("README.md", "# Index\n"),
            File(HelpDocs.ManifestPath, "sections:\n  - title: All\n    pages:\n      - guides/tunnel\nroutes: []\n"),
        ]);

        var hit = Assert.Single(docs.Search("alpha beta"));

        Assert.Equal((HelpHitKind.Text, "help/guides/tunnel"), (hit.Kind, hit.Href));
    }
}
