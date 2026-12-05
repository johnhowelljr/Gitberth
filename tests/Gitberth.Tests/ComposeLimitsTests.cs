using System.Text;
using Gitberth.Compose;
using Gitberth.Sources;

namespace Gitberth.Tests;

/// <summary>
/// Compose files from outside (a paste, an upload, a repo, a fork's pull request) that would never end or overflow the
/// stack, which ends Gitberth's whole process: a service that merges itself, anchors that merge each other or hold
/// themselves, a file nested thousands deep, aliases repeated beyond reason. Each is refused with why and where, by the
/// paste's reader (ComposeParser) and the deploy's (ComposeFiles); and a deep chain of merges that does end still reads.
/// </summary>
public class ComposeLimitsTests
{
    private static IEnumerable<string> Errors(ParsedApp app) => app.Issues.Where(i => i.Severity == ParseSeverity.Error).Select(i => i.Text);

    private const string SelfMerge = """
        services:
          web: &web
            image: nginx:1.27
            <<: *web
        """;

    // x-a merges x-b, which merges x-a: an alias may name an anchor further down the file.
    private const string TwoWay = """
        x-a: &a
          <<: *b
          restart: always
        x-b: &b
          <<: *a
          image: nginx:1.27
        services:
          web:
            <<: *a
        """;

    private const string SelfMergeSays = "The YAML can't be read at line 2, column 8: &web leads back to itself (through << or *), so it would never end.";
    private const string TwoWaySays = "The YAML can't be read at line 1, column 6: &a leads back to itself (through << or *), so it would never end.";

    [Fact]
    public void A_pasted_service_that_merges_itself_is_refused_with_why_and_where()
    {
        Assert.Equal([SelfMergeSays], Errors(ComposeParser.Parse(SelfMerge)));
        var read = ComposeParser.Read(SelfMerge);
        Assert.Empty(read.Services);
        Assert.Equal([SelfMergeSays], read.Issues.Select(i => i.Text));
        // Written in one line, and an anchor given again on the mapping that merges it (the alias names the mapping itself).
        Assert.Contains(Errors(ComposeParser.Parse("services: {web: &w {image: nginx, <<: *w}}\n")), e => e.EndsWith("&w leads back to itself (through << or *), so it would never end.", StringComparison.Ordinal));
        Assert.Contains(Errors(ComposeParser.Parse("x-base: &a {restart: always}\nservices:\n  web: &a\n    image: nginx\n    <<: *a\n")),
            e => e.StartsWith("The YAML can't be read at line 3, column 8: &a leads back to itself", StringComparison.Ordinal));
    }

    [Fact]
    public void Two_anchors_that_merge_each_other_are_refused()
    {
        Assert.Equal([TwoWaySays], Errors(ComposeParser.Parse(TwoWay)));
        Assert.Equal([TwoWaySays], ComposeParser.Read(TwoWay).Issues.Select(i => i.Text));
        // Three, merged through a list of anchors.
        var three = "x-a: &a {<<: [*c], cpus: 1}\nx-b: &b {<<: [*a], restart: always}\nx-c: &c {<<: [*b], image: nginx}\nservices:\n  web:\n    <<: *a\n";
        Assert.Contains(Errors(ComposeParser.Parse(three)), e => e.EndsWith("&a leads back to itself (through << or *), so it would never end.", StringComparison.Ordinal));
    }

    [Fact]
    public void A_deep_chain_of_merges_that_ends_is_read_whole()
    {
        var app = ComposeParser.Parse(Chain(50));

        Assert.True(app.Ok, string.Join(" ", Errors(app)));
        // From the far end of the chain, through 50 merges; the nearest anchor's hostname wins, and the service's own name.
        Assert.Equal("nginx:1.27", app.Settings.Image);
        Assert.Equal("always", app.Settings.Restart.Name);
        Assert.Equal("level-49", app.Settings.Hostname);
        Assert.Equal("shop", app.Name);
        Assert.Equal(["web"], ComposeParser.Read(Chain(50)).Services);
    }

    [Fact]
    public void A_chain_of_merges_deeper_than_gitberth_reads_is_refused()
    {
        var error = Assert.Single(Errors(ComposeParser.Parse(Chain(150))));
        Assert.StartsWith("The YAML can't be read at line ", error);
        Assert.EndsWith(": with its aliases followed, it nests deeper than 100 levels, which Gitberth doesn't read.", error);
    }

    [Fact]
    public void A_file_nested_thousands_deep_is_refused_before_its_read()
    {
        var error = Assert.Single(Errors(ComposeParser.Parse(Nested(10_000))));
        Assert.StartsWith("The YAML can't be read at line 4, column ", error);
        Assert.EndsWith(": it nests deeper than 100 levels, which Gitberth doesn't read.", error);
        Assert.Equal(error, Assert.Single(ComposeParser.Read(Nested(10_000)).Issues).Text);
        // As deep as it may be (100 levels with the file's, the services' and web's own): read; one more is refused.
        Assert.DoesNotContain(Errors(ComposeParser.Parse(Nested(97))), e => e.StartsWith("The YAML", StringComparison.Ordinal));
        Assert.Contains(Errors(ComposeParser.Parse(Nested(98))), e => e.EndsWith("it nests deeper than 100 levels, which Gitberth doesn't read.", StringComparison.Ordinal));
    }

    [Fact]
    public void Merges_repeated_beyond_reason_are_refused_rather_than_followed_for_ever()
    {
        // Each anchor merges the one before it ten times: written out, the service would have hundreds of thousands of values.
        var yaml = new StringBuilder("x-0: &l0 {stop_signal: SIGTERM}\n");
        for (var i = 1; i <= 5; i++) yaml.Append($"x-{i}: &l{i} {{<<: [{string.Join(", ", Enumerable.Repeat($"*l{i - 1}", 10))}]}}\n");
        yaml.Append("services:\n  web:\n    <<: *l5\n    image: nginx:1.27\n");

        Assert.Equal(["The YAML can't be read at line 1, column 1: its aliases (*) would add more than 100,000 values once written out, which Gitberth doesn't read."],
            Errors(ComposeParser.Parse(yaml.ToString())));
    }

    // ---- The deploy's reader (a repo's or an upload's file, a pasted whole file, a template's) ----

    [Fact]
    public void A_compose_file_that_merges_or_holds_itself_is_refused_with_why_and_where()
    {
        Assert.Equal(SelfMergeSays, ComposeFiles.Read(SelfMerge).Error);
        Assert.Equal(TwoWaySays, ComposeFiles.Read(TwoWay).Error);
        // A plain alias inside its own anchor: every value is read for the variables it uses, so this one too.
        Assert.Equal("The YAML can't be read at line 1, column 6: &a leads back to itself (through << or *), so it would never end.",
            ComposeFiles.Read("x-a: &a\n  b: *a\nservices:\n  web:\n    image: nginx\n").Error);
        Assert.EndsWith("&s leads back to itself (through << or *), so it would never end.", ComposeFiles.Read("x-s: &s [1, *s]\nservices:\n  web:\n    image: nginx\n").Error);
        Assert.Empty(ComposeFiles.Read(SelfMerge).Services);
    }

    [Fact]
    public void A_compose_file_nested_too_deep_or_repeating_beyond_reason_is_refused_and_a_deep_chain_that_ends_is_read()
    {
        Assert.EndsWith(": it nests deeper than 100 levels, which Gitberth doesn't read.", ComposeFiles.Read(Nested(10_000)).Error);
        Assert.EndsWith(": with its aliases followed, it nests deeper than 100 levels, which Gitberth doesn't read.", ComposeFiles.Read(Chain(150)).Error);

        // Lists of lists of the same list: written out, more than a hundred thousand values.
        var yaml = new StringBuilder("x-0: &l0 [v, v, v, v, v, v, v, v, v, v]\n");
        for (var i = 1; i <= 5; i++) yaml.Append($"x-{i}: &l{i} [{string.Join(", ", Enumerable.Repeat($"*l{i - 1}", 10))}]\n");
        yaml.Append("services:\n  web:\n    image: nginx:1.27\n");
        Assert.Equal("The YAML can't be read at line 1, column 1: its aliases (*) would add more than 100,000 values once written out, which Gitberth doesn't read.",
            ComposeFiles.Read(yaml.ToString()).Error);

        var chain = ComposeFiles.Read(Chain(50));
        Assert.Null(chain.Error);
        var web = Assert.Single(chain.Services);
        Assert.Equal(("web", "nginx:1.27"), (web.Name, web.Image));
        Assert.Equal([new ComposePort(80, 8080)], web.Ports);
    }

    // ---- Keys, which YamlDotNet hashes whole as it reads a file, for both readers ----

    private const string KeySays = "a key is a list, a mapping or an alias (*), which a Compose file never has.";

    [Fact]
    public void A_key_that_holds_itself_is_refused_by_both_readers_before_yamldotnet_reads_it()
    {
        // A list key that holds itself: YamlDotNet hashes each key as it builds the file's tree, its aliases followed, so it
        // would overflow the stack there, before any check of Gitberth's could look at it.
        const string SelfKey = "? &k [*k]\n: x\n";
        const string Says = "The YAML can't be read at line 1, column 3: " + KeySays;
        Assert.Equal([Says], Errors(ComposeParser.Parse(SelfKey)));
        Assert.Equal([Says], ComposeParser.Read(SelfKey).Issues.Select(i => i.Text));
        Assert.Equal(Says, ComposeFiles.Read(SelfKey).Error);

        // In a service, a mapping that holds itself, and in a second document (YamlDotNet builds every one).
        Assert.Equal("The YAML can't be read at line 4, column 7: " + KeySays, ComposeFiles.Read("services:\n  web:\n    image: nginx\n    ? &k [*k]\n    : x\n").Error);
        Assert.Equal("The YAML can't be read at line 1, column 3: " + KeySays, ComposeFiles.Read("? &m {a: *m}\n: x\n").Error);
        Assert.Equal(["The YAML can't be read at line 5, column 3: " + KeySays], Errors(ComposeParser.Parse("services:\n  web:\n    image: nginx\n---\n? &k [*k]\n: x\n")));
    }

    [Fact]
    public void Keys_that_double_are_refused_at_once_and_keys_as_compose_files_have_them_still_read()
    {
        // Each key a list of the one before, twice: hashing them would walk tens of millions of values, and each key more
        // doubles that; nothing repeats in the values, which are all the readers walk.
        var yaml = new StringBuilder("services:\n  web:\n    image: nginx:1.27\nx-keys:\n  ? &a0 [x, x]\n  : 0\n");
        for (var i = 1; i <= 24; i++) yaml.Append($"  ? &a{i} [*a{i - 1}, *a{i - 1}]\n  : {i}\n");
        const string Says = "The YAML can't be read at line 5, column 5: " + KeySays;
        Assert.Equal(Says, ComposeFiles.Read(yaml.ToString()).Error);
        Assert.Equal([Says], Errors(ComposeParser.Parse(yaml.ToString())));
        // An alias as a key, and a mapping.
        Assert.Equal("The YAML can't be read at line 3, column 3: " + KeySays, ComposeFiles.Read("x-a: &a [x, x]\nx-b:\n  *a : 1\nservices:\n  web:\n    image: nginx\n").Error);
        Assert.Equal("The YAML can't be read at line 1, column 3: " + KeySays, ComposeFiles.Read("? {a: 1}\n: x\nservices:\n  web:\n    image: nginx\n").Error);

        // Keys as Compose files have them: plain, anchored, given with ?, with merges, and mappings in lists.
        const string Plain = """
            x-base: &base
              restart: always
            services:
              &web web:
                <<: *base
                image: nginx:1.27
                ports: [{target: 80, published: 8080}]
              ? db
              :
                image: postgres:17
            """;
        var info = ComposeFiles.Read(Plain);
        Assert.Null(info.Error);
        Assert.Equal(["web", "db"], info.Services.Select(s => s.Name));
        Assert.Equal([new ComposePort(80, 8080)], info.Services[0].Ports);
        var app = ComposeParser.Parse(Plain, "web");
        Assert.True(app.Ok, string.Join(" ", Errors(app)));
        Assert.Equal(("nginx:1.27", "always"), (app.Settings.Image, app.Settings.Restart.Name));
    }

    // A chain of anchors, each merging the one before it, and a service merging the last: its image, restart and port
    // come from the first, its hostname from the last.
    private static string Chain(int links)
    {
        var yaml = new StringBuilder("x-0: &x0\n  image: nginx:1.27\n  restart: always\n  ports: [\"8080:80\"]\n  hostname: level-0\n");
        for (var i = 1; i < links; i++) yaml.Append($"x-{i}: &x{i}\n  <<: *x{i - 1}\n  hostname: level-{i}\n");
        return yaml.Append($"services:\n  web:\n    <<: *x{links - 1}\n    container_name: shop\n").ToString();
    }

    // A service whose command is a list nested so many lists deep.
    private static string Nested(int depth) =>
        $"services:\n  web:\n    image: nginx:1.27\n    command: {new string('[', depth)}sh{new string(']', depth)}\n";
}
