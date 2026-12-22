using System.Formats.Tar;
using System.IO.Compression;

namespace Gitberth.Cli.Tests;

/// <summary>The command line's parts on their own: its arguments, the saved sign-in, .env.local's quoting, a folder's packing.</summary>
public sealed class PartsTests
{
    private static readonly OptionSpec[] Specs = [new("follow", 'f'), new("tail", 'n', true), new("app", TakesValue: true)];

    [Fact]
    public void Options_come_long_short_with_equals_or_after_and_plain_words_keep_their_order()
    {
        var a = CliArgs.Parse("logs", ["shop", "-f", "--tail=50", "--app", "web", "--", "-not-an-option"], Specs, 2);

        Assert.Equal(["shop", "-not-an-option"], a.Positionals);
        Assert.True(a.Has("follow"));
        Assert.Equal(("50", "web"), (a.Value("tail"), a.Value("app")));
        Assert.Null(a.At(2));
        Assert.Equal("40", CliArgs.Parse("logs", ["-n", "40"], Specs, 1).Value("tail"));
    }

    [Theory]
    [InlineData(new[] { "--nope" }, "gitberth logs has no option --nope. See gitberth logs --help.")]
    [InlineData(new[] { "--tail" }, "--tail needs a value after it.")]
    [InlineData(new[] { "-f", "--follow" }, "--follow is given twice: give it once.")]
    [InlineData(new[] { "--follow=yes" }, "--follow takes no value.")]
    [InlineData(new[] { "-fn" }, "-fn isn't an option of gitberth logs: give short options one at a time, like -f.")]
    [InlineData(new[] { "a", "b", "c" }, "gitberth logs doesn't take c here. See gitberth logs --help.")]
    public void A_wrong_word_is_a_usage_error_said_in_a_sentence(string[] words, string said)
    {
        var ex = Assert.Throws<CliException>(() => CliArgs.Parse("logs", words, Specs, 2));
        Assert.Equal((ExitCodes.Usage, said), (ex.ExitCode, ex.Message));
    }

    [Fact]
    public void The_sign_in_is_saved_for_its_user_alone_and_the_variables_win_over_it()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-cfg-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var env = new Dictionary<string, string> { [CliConfig.ConfigVariable] = Path.Combine(dir, "gitberth", "config.json") };
            var config = new CliConfig(n => env.GetValueOrDefault(n));
            var none = Assert.Throws<CliException>(config.Resolve);
            Assert.Equal((ExitCodes.SignIn, "Not signed in: run gitberth login (or set GITBERTH_URL and GITBERTH_TOKEN)."), (none.ExitCode, none.Message));

            config.Save("http://10.0.0.5:8080", CliRig.Token);

            Assert.Equal(new SignIn("http://10.0.0.5:8080", CliRig.Token, config.Path), config.Resolve());
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(config.Path));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(config.Path)!));
            }
            env[CliConfig.UrlVariable] = "gitberth.example.com";
            env[CliConfig.TokenVariable] = "gbt_" + new string('z', 43);
            Assert.Equal(new SignIn("http://gitberth.example.com", "gbt_" + new string('z', 43), CliConfig.TokenVariable), config.Resolve());

            Assert.True(config.Remove());
            Assert.False(File.Exists(config.Path));
            Assert.False(config.Remove());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("192.168.1.10:8080", "http://192.168.1.10:8080")]
    [InlineData(" https://gitberth.example.com/apps/gb-shop ", "https://gitberth.example.com")]
    [InlineData("http://gitberth.example.com:8080/api/v1/", "http://gitberth.example.com:8080")]
    [InlineData("ftp://gitberth.example.com", null)]
    [InlineData("", null)]
    public void An_address_is_taken_as_typed_down_to_gitberths_root(string typed, string? root) =>
        Assert.Equal(root, CliConfig.NormalizeUrl(typed));

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("has \"double\" quotes, $DOLLARS and # hashes", "'has \"double\" quotes, $DOLLARS and # hashes'")]
    [InlineData("", "''")]
    [InlineData("it's", "\"it's\"")]
    [InlineData("-----BEGIN KEY-----\nabc\n-----END KEY-----\n", "\"-----BEGIN KEY-----\\nabc\\n-----END KEY-----\\n\"")]
    [InlineData("line\r\nwith \"both\" 'quotes'", "\"line\\r\\nwith \\\"both\\\" 'quotes'\"")]
    [InlineData("C:\\path\\to", "'C:\\path\\to'")]
    public void A_value_is_quoted_so_dotenv_reads_it_back(string value, string written) => Assert.Equal(written, DotEnv.Quote(value));

    [Fact]
    public void A_dotenv_file_is_sorted_with_secrets_not_pulled_and_unreadable_names_said_as_comments()
    {
        var text = DotEnv.Write([new("ZED", "last"), new("API_URL", "https://api.example.com"), new("STRIPE_KEY", null), new("BAD NAME", "x")], ["Pulled by a test."]);

        Assert.Equal("# Pulled by a test.\nAPI_URL='https://api.example.com'\n# BAD NAME is left out: dotenv can't read a name like it.\n"
            + "# STRIPE_KEY is secret: an Admin token pulls its value.\nZED='last'\n", text);
    }

    [Fact]
    public void A_folder_is_packed_without_what_the_build_makes_again()
    {
        var root = Path.Combine(Path.GetTempPath(), "gitberth-pack-" + Guid.NewGuid().ToString("N")[..8]);
        var folder = Path.Combine(root, "my site!");
        try
        {
            foreach (var (path, text) in new[]
            {
                ("index.html", "<h1>hi</h1>"), ("css/app.css", "body{}"), (".env.example", "A=1"),
                (".git/HEAD", "ref"), ("node_modules/x/index.js", "x"), ("web/node_modules/y.js", "y"), (".venv/bin/python", "p"),
                ("venv/x", "v"), ("api/__pycache__/a.pyc", "c"), (".next/cache/a", "a"), (".next/server/page.js", "page"), ("css/.DS_Store", "ds"),
            })
            {
                var full = Path.Combine(folder, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }

            var packed = FolderArchive.Pack(folder, Path.Combine(root, "tmp"));

            Assert.Equal("my-site.tar.gz", packed.FileName);
            Assert.Equal((4, 11L + 6 + 3 + 4), (packed.Files, packed.Bytes));
            Assert.Equal([".git", ".next/cache", ".venv", "api/__pycache__", "css/.DS_Store", "node_modules", "venv", "web/node_modules"], packed.LeftOut);
            var names = new List<string>();
            using (var tar = new TarReader(new GZipStream(File.OpenRead(packed.Archive), CompressionMode.Decompress)))
                while (tar.GetNextEntry() is { } entry)
                    if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile) names.Add(entry.Name);
            Assert.Equal([".env.example", ".next/server/page.js", "css/app.css", "index.html"], names.Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(new[] { "node_modules", "a.js" }, true)]
    [InlineData(new[] { "src", ".git" }, true)]
    [InlineData(new[] { ".next", "cache", "x" }, true)]
    [InlineData(new[] { ".next", "static", "x" }, false)]
    [InlineData(new[] { "a", ".DS_Store" }, true)]
    [InlineData(new[] { ".DS_Store", "a" }, false)]
    [InlineData(new[] { "venvs", "a" }, false)]
    public void The_left_out_list_is_gitberths_own(string[] parts, bool leftOut) => Assert.Equal(leftOut, FolderArchive.LeftOut(parts));
}
