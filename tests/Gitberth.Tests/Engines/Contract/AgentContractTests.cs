using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Docker;
using Gitberth.Logs;
using Gitberth.Network;
using Gitberth.Workbench;
using Xunit.Sdk;

namespace Gitberth.Tests.Engines.Contract;

/// <summary>A test of Gitberth's agent: skipped unless <see cref="AgentContractTests.Variable"/> names the agents to test.</summary>
public sealed class AgentContractFactAttribute : FactAttribute
{
    public AgentContractFactAttribute()
    {
        if (AgentContractTests.Agents.Count == 0)
            Skip = $"Runs against published agents: set {AgentContractTests.Variable} (name=host pairs) and {AgentContractTests.KeyVariable} to run it.";
    }
}

/// <summary>
/// The agent's contract (src/Gitberth.Agent): the published static file as the first process of throwaway containers, a
/// sample app in each, reached only through Gitberth's own DockerApi with the containers' key, as the Proxmox engine will
/// reach it. Its runner publishes the agent, starts the containers on a network of their own and runs these tests there:
/// GITBERTH_AGENT_CONTRACT names each "image=host" (alpine, debian), GITBERTH_AGENT_CONTRACT_KEY is their key, and
/// GITBERTH_AGENT_CONTRACT_DOCKER the Docker engine they run on,
/// for the stop tests, which stop "&lt;host&gt;-stop" and kill "&lt;host&gt;-pwr" (containers of the run's own; nothing else is
/// touched). The sample (its run.json) runs as nobody in /srv/sample, says hello on stdout and stderr, listens on 8080,
/// keeps /tmp/healthy for its health check (every second, two failures in a row unhealthy), prints "got HUP" on SIGHUP,
/// and ends on its stop signal, SIGUSR1, with 42, after 2000 lines of 1 KiB when /tmp/burst is there (on SIGTERM, which
/// the agent must never pass it, with 43). On debian,
/// which has GNU tools, the Files operations are compared byte for byte with AppFiles' own helper scripts on the same tree.
/// </summary>
public sealed class AgentContractTests
{
    public const string Variable = "GITBERTH_AGENT_CONTRACT", KeyVariable = "GITBERTH_AGENT_CONTRACT_KEY", DockerVariable = "GITBERTH_AGENT_CONTRACT_DOCKER";

    private const string Container = "app";
    private const string Agent = "/.gitberth/gitberth-agent";
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];

    /// <summary>The agents named: (image, host).</summary>
    public static IReadOnlyList<(string Image, string Host)> Agents =>
        (Environment.GetEnvironmentVariable(Variable) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && p[1].Length > 0).Select(p => (p[0], p[1])).ToList();

    private static string Key => Environment.GetEnvironmentVariable(KeyVariable) ?? "";

    private static DockerApi Api(string host, string? key = null) => DockerApi.ForAgent(host, key ?? Key);

    // Each test on every agent, saying which one failed.
    private static async Task EachAsync(Func<string, string, DockerApi, Task> test)
    {
        foreach (var (image, host) in Agents)
        {
            using var api = Api(host);
            try
            {
                await test(image, host, api);
            }
            catch (Exception ex) when (ex is XunitException or DockerApiException or IOException or TimeoutException)
            {
                throw new XunitException($"On {image} ({host}): {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    [AgentContractFact]
    public Task Says_its_version_and_answers_ping() => EachAsync(async (_, host, api) =>
    {
        Assert.Equal(new Version(1, 47), await api.ApiVersionAsync());
        Assert.Matches(@"^\d+\.\d+\.\d+$", await api.EngineVersionAsync());
        Assert.Contains("Gitberth agent", await api.VersionAnswerAsync());
        Assert.Equal("OK", await api.SendAsync(HttpMethod.Get, "_ping"));
        // The app it started listens.
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, 8080);
        using var reader = new StreamReader(tcp.GetStream());
        Assert.Equal("hello", await reader.ReadLineAsync());
    });

    [AgentContractFact]
    public Task Refuses_a_call_without_its_key_or_with_a_wrong_one_the_hijack_too() => EachAsync(async (_, host, _) =>
    {
        using var plain = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://{host}:{DockerApi.AgentPort}/") };
        using var none = await plain.GetAsync("version");
        Assert.Equal(401, (int)none.StatusCode);
        Assert.NotNull(JsonNode.Parse(await none.Content.ReadAsStringAsync())?["message"]);

        using var wrong = Api(host, "not-" + Key);
        var refused = await Assert.ThrowsAsync<DockerApiException>(() => wrong.ApiVersionAsync());
        Assert.Equal(401, refused.Status);
        Assert.DoesNotContain(Key, refused.Message, StringComparison.Ordinal);

        // The hijack written by hand, as DockerApi writes it, without the key and with a wrong one: refused before anything runs.
        foreach (var authorization in new[] { "", $"Authorization: Bearer not-{Key}\r\n" })
        {
            var (status, body) = await HijackHeadAsync(host, authorization);
            Assert.Equal(401, status);
            Assert.NotNull(JsonNode.Parse(body)?["message"]);
        }
    });

    [AgentContractFact]
    public Task Gives_the_apps_logs_by_tail_and_since_and_follows_them() => EachAsync(async (_, host, api) =>
    {
        var all = await Eventually.UntilAsync(async () =>
            LogStream.Text(await api.ContainerLogsAsync(Container, 100), tty: false) is var text && text.Contains("sample: to stderr", StringComparison.Ordinal) ? text : null,
            "the sample's first lines");
        Assert.Contains("sample: hello hello from 65534:65534 in /srv/sample", all);

        // Followed from now, with Docker's stamps: a line it writes later comes as it's written.
        var since = DateTime.UtcNow.AddSeconds(-1);
        using var follow = await api.FollowLogsAsync(Container, since);
        await using var body = await follow.Content.ReadAsStreamAsync();
        var lines = new List<RawLine>();
        var reading = ReadLinesAsync(body, lines);
        await RunAsync(api, ["sh", "-c", "kill -HUP $(cat /tmp/sample.pid)"]);
        await Eventually.UntilAsync(() => Has(lines, "sample: got HUP"), "the follow to bring the line written after it started", TimeSpan.FromSeconds(20));
        var hup = Line(lines, "sample: got HUP");
        Assert.InRange(hup.Time, since, DateTime.UtcNow.AddSeconds(5));
        Assert.False(reading.IsCompleted, "the follow ended while the app still runs");

        // The last line alone, and only what came since a time.
        Assert.Equal(["sample: got HUP"], Lines(LogStream.Text(await api.ContainerLogsAsync(Container, 1), tty: false)));
        var afterHup = (hup.Time - DateTime.UnixEpoch).Ticks;
        var sinceText = $"{afterHup / TimeSpan.TicksPerSecond}.{afterHup % TimeSpan.TicksPerSecond * 100:D9}";
        Assert.Equal(["sample: got HUP"], Lines(LogStream.Text(await RawLogsAsync(host, $"since={sinceText}"), tty: false)));
        Assert.Empty(Lines(LogStream.Text(await RawLogsAsync(host, $"since={afterHup / TimeSpan.TicksPerSecond + 3600}"), tty: false)));
        Assert.DoesNotContain("sample: to stderr", LogStream.Text(await RawLogsAsync(host, "tail=all", stderr: false), tty: false));
    });

    [AgentContractFact]
    public Task Runs_a_command_with_its_output_input_and_exit_code() => EachAsync(async (image, _, api) =>
    {
        var said = await RunAsync(api, ["sh", "-c", "echo \"$GBCONTRACT_WORD\"; echo trouble >&2; exit 3"], env: new() { ["GBCONTRACT_WORD"] = "hello" });
        Assert.Equal((3, "hello\n", "trouble"), (said.Exit, Text(said.Out), said.Err));

        var fed = await RunAsync(api, ["cat"], Encoding.UTF8.GetBytes("fed through stdin"));
        Assert.Equal((0, "fed through stdin"), (fed.Exit, Text(fed.Out)));

        // As the image's user, in its folder, with the container's environment and none of the agent's.
        var who = await RunAsync(api, ["sh", "-c", "id -u; pwd; echo \"$GBCONTRACT_GREETING\"; env | grep -c GITBERTH_AGENT || true"]);
        Assert.Equal("65534\n/srv/sample\nhi\n0\n", Text(who.Out));

        // A command that isn't there: Docker's exit code and words, which Gitberth's terminal reads as "no shell".
        var missing = await RunAsync(api, ["/bin/nope"]);
        Assert.Equal(127, missing.Exit);
        Assert.Contains("no such file or directory", missing.Err, StringComparison.OrdinalIgnoreCase);
        var unknown = await RunAsync(api, ["nope-gbcontract"]);
        Assert.Equal(127, unknown.Exit);
        Assert.Contains("executable file not found", unknown.Err, StringComparison.Ordinal);

        var shell = await RunAsync(api, ["/bin/sh", "-c", TerminalSessions.ShellProbe]);
        var probe = Text(shell.Out).Trim();
        if (image == "debian") Assert.EndsWith("/bash", probe);
        else Assert.Equal("/bin/sh", probe);
    });

    [AgentContractFact]
    public Task Gives_a_terminal_that_echoes_and_follows_its_size() => EachAsync(async (_, _, api) =>
    {
        await using (var terminal = await api.OpenTerminalAsync(Container, ["/bin/sh"], "0", cols: 80, rows: 24))
        {
            var seen = new StringBuilder();
            var reading = PumpAsync(terminal.Stream, seen);
            await terminal.Stream.WriteAsync("tty; stty size; echo uid-$(id -u); echo gb-$((40+2))\n"u8.ToArray());
            await Eventually.UntilAsync(() => Said(seen).Contains("gb-42", StringComparison.Ordinal), "the terminal to echo", TimeSpan.FromSeconds(20));
            Assert.Matches(@"/dev/pts/\d+", Said(seen));
            Assert.Contains("24 80", Said(seen));
            Assert.Contains("uid-0", Said(seen));

            await api.ResizeTerminalAsync(terminal.Id, cols: 100, rows: 40);
            await terminal.Stream.WriteAsync("stty size\n"u8.ToArray());
            await Eventually.UntilAsync(() => Said(seen).Contains("40 100", StringComparison.Ordinal), "the new size", TimeSpan.FromSeconds(20));

            await terminal.Stream.WriteAsync("exit 7\n"u8.ToArray());
            await reading.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(7, await api.ExecExitCodeAsync(terminal.Id));
        }

        // Gitberth's half-close hangs the shell up.
        await using var hung = await api.OpenTerminalAsync(Container, ["/bin/sh"], null, cols: 80, rows: 24);
        var output = new StringBuilder();
        var ends = PumpAsync(hung.Stream, output);
        await hung.Stream.WriteAsync("echo ready\n"u8.ToArray());
        await Eventually.UntilAsync(() => Said(output).Contains("ready", StringComparison.Ordinal), "the second terminal", TimeSpan.FromSeconds(20));
        hung.EndInput();
        await ends.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(await Eventually.UntilAsync(async () => await api.ExecExitCodeAsync(hung.Id) is { } code ? (object)code : null, "the hung-up shell's end"));
    });

    [AgentContractFact]
    public Task Does_the_files_operations_as_the_helper_scripts_do() => EachAsync(async (image, _, api) =>
    {
        var root = $"/tmp/gbfiles-{_run}";
        var vol = $"{root}/vol";
        await SetUpTreeAsync(api, vol, root);
        var mount = new FileMount(null, vol, vol, ReadOnly: false);

        // list: AppFiles' own parser reads it.
        var listed = await FilesAsync(api, "list", vol, "rw", "");
        Assert.Equal(0, listed.Exit);
        var entries = AppFiles.Parse(listed.Out);
        Assert.Equal(["sp ace", "sub", ".hidden", "big.bin", "dangling", "link-abs", "link-in", "link-out", "note.txt", "zeros.bin"], entries.Select(e => e.Name));
        var note = entries.Single(e => e.Name == "note.txt");
        Assert.Equal((FileType.File, 6L, "0600", 65534), (note.Type, note.Size, note.Mode, note.Uid));
        Assert.Equal((FileType.Link, "../outside"), (entries.Single(e => e.Name == "link-out").Type, entries.Single(e => e.Name == "link-out").LinkTarget));
        Assert.Equal(FileType.Folder, entries.Single(e => e.Name == "sub").Type);

        // Refusals, with the scripts' codes and AppFiles' sentences for them (the path as AppFiles names it).
        const string Outside = "That path leads outside the volume (through a link), so Gitberth doesn't follow it.";
        foreach (var (op, args, exit, path, sentence) in new (string, string[], int, string, string)[]
                 {
                     ("list", ["missing"], 4, "missing", "missing isn't there any more: the folder was changed meanwhile."),
                     ("list", ["note.txt"], 7, "note.txt", $"{vol} is a single file, not a folder: Gitberth browses folders."),
                     ("list", ["link-out"], 3, "link-out", Outside),
                     ("list", ["../outside"], 3, "../outside", Outside),
                     ("read", ["link-abs", "1048576"], 3, "link-abs", Outside),
                     ("read", ["zeros.bin", "1024"], 6, "zeros.bin", "It's larger than 1 MiB, the most the editor takes."),
                     ("read", ["sub", "-1"], 4, "sub", "sub isn't there any more: the folder was changed meanwhile."),
                     ("archive", ["note.txt"], 4, "note.txt", "note.txt isn't there any more: the folder was changed meanwhile."),
                     ("write", ["missing", "x"], 4, "missing/x", "missing/x isn't there any more: the folder was changed meanwhile."),
                     ("folder", ["", "sub"], 5, "sub", ""),
                     ("rename", ["", "missing", "y"], 4, "missing", "missing isn't there any more: the folder was changed meanwhile."),
                     ("delete", ["", "../outside"], 3, "../outside", Outside),
                 })
        {
            var r = await FilesAsync(api, op, vol, "rw", args);
            Assert.True(r.Exit == exit, $"{op} {string.Join(' ', args)}: exit {r.Exit} ({r.Err}), not {exit}");
            if (sentence.Length > 0) Assert.Equal(sentence, AppFiles.Sentence(r.Exit, r.Err, path, mount));
        }

        // read: the file, links to a file inside followed.
        Assert.Equal("hello\n", Text((await FilesAsync(api, "read", vol, "rw", "note.txt", "1048576")).Out));
        Assert.Equal("hello\n", Text((await FilesAsync(api, "read", vol, "rw", "link-in", "-1")).Out));

        // archive: a .tar.gz of the folder's contents, as tar -czf - . writes them.
        var archived = await FilesAsync(api, "archive", vol, "rw", "sub");
        Assert.Equal(0, archived.Exit);
        Assert.Equal(["./", "./a", "./deeper/", "./deeper/b"], (await TarEntriesAsync(archived.Out)).Select(e => e.Name).Order(StringComparer.Ordinal));

        // write: kept only with its marker after the content, which comes off; an existing file keeps its mode.
        const string Marker = "0123456789abcdef0123456789abcdef";
        Assert.Equal(0, (await FilesAsync(api, "write", vol, "rw", ["", "new.txt", Marker], "fresh\n" + Marker)).Exit);
        Assert.Equal(0, (await FilesAsync(api, "write", vol, "rw", ["", "note.txt", Marker], "edited\n" + Marker)).Exit);
        var cut = await FilesAsync(api, "write", vol, "rw", ["", "big.bin", Marker], "half of it");
        Assert.Equal((9, "cut short"), (cut.Exit, cut.Err));
        var folder = await FilesAsync(api, "write", vol, "rw", ["", "sub", Marker], "x" + Marker);
        Assert.Equal((5, "a folder"), (folder.Exit, folder.Err));
        var after = AppFiles.Parse((await FilesAsync(api, "list", vol, "rw", "")).Out);
        Assert.Equal(("0644", 6L), (after.Single(e => e.Name == "new.txt").Mode, after.Single(e => e.Name == "new.txt").Size));
        Assert.Equal(("0600", 7L), (after.Single(e => e.Name == "note.txt").Mode, after.Single(e => e.Name == "note.txt").Size));
        Assert.Equal(3L, after.Single(e => e.Name == "big.bin").Size);
        Assert.DoesNotContain(after, e => e.Name.StartsWith(".gitberth-upload-", StringComparison.Ordinal));

        // folder, rename, delete (a link goes itself, never what it points to).
        Assert.Equal(0, (await FilesAsync(api, "folder", vol, "rw", "", "made")).Exit);
        Assert.Equal(0, (await FilesAsync(api, "rename", vol, "rw", "", "new.txt", "renamed.txt")).Exit);
        Assert.Equal(0, (await FilesAsync(api, "delete", vol, "rw", "", "sub")).Exit);
        Assert.Equal(0, (await FilesAsync(api, "delete", vol, "rw", "", "link-out")).Exit);
        var final = AppFiles.Parse((await FilesAsync(api, "list", vol, "rw", "")).Out);
        Assert.Equal(["made", "sp ace", ".hidden", "big.bin", "dangling", "link-abs", "link-in", "note.txt", "renamed.txt", "zeros.bin"], final.Select(e => e.Name));
        Assert.Equal("0755", final.Single(e => e.Name == "made").Mode);
        Assert.Equal("secret", Text((await RunAsync(api, ["cat", $"{root}/outside/secret"])).Out));

        // Read-only: nothing changes.
        var ro = await FilesAsync(api, "delete", vol, "ro", "", "note.txt");
        Assert.Equal((10, "read-only"), (ro.Exit, ro.Err));
        Assert.Contains(AppFiles.Parse((await FilesAsync(api, "list", vol, "ro", "")).Out), e => e.Name == "note.txt");

        if (image == "debian") await SameAsTheScriptsAsync(api, root);
        await RunAsync(api, ["rm", "-rf", root]);
    });

    // On an image with GNU tools: each operation through the agent and through AppFiles' helper script (its root the
    // volume's path), on the same tree for reads, and on twin trees for changes: the same bytes, words and exit codes.
    private async Task SameAsTheScriptsAsync(DockerApi api, string root)
    {
        var vol = $"{root}/twin-a";
        await SetUpTreeAsync(api, vol, root);
        foreach (var (op, script, args) in new (string, string, string[])[]
                 {
                     ("list", AppFiles.ListScript, [""]), ("list", AppFiles.ListScript, ["sub"]), ("list", AppFiles.ListScript, ["missing"]),
                     ("list", AppFiles.ListScript, ["note.txt"]), ("list", AppFiles.ListScript, ["link-out"]), ("list", AppFiles.ListScript, ["sp ace"]),
                     ("read", AppFiles.ReadScript, ["note.txt", "1048576"]), ("read", AppFiles.ReadScript, ["link-in", "-1"]),
                     ("read", AppFiles.ReadScript, ["zeros.bin", "1024"]), ("read", AppFiles.ReadScript, ["link-abs", "-1"]),
                     ("read", AppFiles.ReadScript, ["dangling", "-1"]), ("read", AppFiles.ReadScript, ["sub", "-1"]),
                     ("archive", AppFiles.ArchiveScript, ["note.txt"]), ("archive", AppFiles.ArchiveScript, ["link-out"]),
                 })
        {
            var agent = await FilesAsync(api, op, vol, "rw", args);
            var helper = await ScriptAsync(api, script, vol, args);
            Assert.True(agent.Out.AsSpan().SequenceEqual(helper.Out) && agent.Err == helper.Err && agent.Exit == helper.Exit,
                $"{op} {string.Join(' ', args)}: the agent gave {agent.Exit} \"{agent.Err}\" [{Convert.ToHexString(agent.Out)}], the script {helper.Exit} \"{helper.Err}\" [{Convert.ToHexString(helper.Out)}]");
        }
        // The archive's entries: names, types, modes, owners, sizes, links and contents.
        var tarAgent = await TarEntriesAsync((await FilesAsync(api, "archive", vol, "rw", "")).Out);
        var tarHelper = await TarEntriesAsync((await ScriptAsync(api, AppFiles.ArchiveScript, vol, [""])).Out);
        Assert.Equal(tarHelper.OrderBy(e => e.Name, StringComparer.Ordinal), tarAgent.OrderBy(e => e.Name, StringComparer.Ordinal));

        // Changes, on twins: the same outcome, and the same tree after (names, types, sizes, modes, owners, links).
        const string Marker = "fedcba9876543210fedcba9876543210";
        foreach (var (op, script, args, input) in new (string, string, string[], string?)[]
                 {
                     ("write", AppFiles.WriteScript, ["", "new.txt", Marker], "fresh\n" + Marker),
                     ("write", AppFiles.WriteScript, ["", "note.txt", Marker], "edited\n" + Marker),
                     ("write", AppFiles.WriteScript, ["", "big.bin", Marker], "cut"),
                     ("write", AppFiles.WriteScript, ["sub", "a", Marker], "deep\n" + Marker),
                     ("write", AppFiles.WriteScript, ["", "sub", Marker], "x" + Marker),
                     ("write", AppFiles.WriteScript, ["missing", "x", Marker], "x" + Marker),
                     ("folder", AppFiles.FolderScript, ["", "made"], null), ("folder", AppFiles.FolderScript, ["", "sub"], null),
                     ("folder", AppFiles.FolderScript, ["", "dangling"], null), ("folder", AppFiles.FolderScript, ["missing", "x"], null),
                     ("rename", AppFiles.RenameScript, ["", "big.bin", "moved.bin"], null), ("rename", AppFiles.RenameScript, ["", "missing", "y"], null),
                     ("rename", AppFiles.RenameScript, ["", "zeros.bin", "sub"], null),
                     ("delete", AppFiles.DeleteScript, ["", "sub"], null), ("delete", AppFiles.DeleteScript, ["", "link-out"], null),
                     ("delete", AppFiles.DeleteScript, ["", "missing"], null),
                 })
        {
            var (a, b) = ($"{root}/twin-a", $"{root}/twin-b");
            await SetUpTreeAsync(api, a, root);
            await SetUpTreeAsync(api, b, root);
            var agent = await FilesAsync(api, op, a, "rw", args, input);
            var helper = await ScriptAsync(api, script, b, args, input);
            var (treeA, treeB) = (await TreeAsync(api, a), await TreeAsync(api, b));
            Assert.True(agent.Exit == helper.Exit && agent.Err == helper.Err && treeA == treeB,
                $"{op} {string.Join(' ', args)}: the agent gave {agent.Exit} \"{agent.Err}\", the script {helper.Exit} \"{helper.Err}\"; trees:\n{treeA}\n---\n{treeB}");
        }

        // M6a3: the one write the agent does otherwise than the helper script. Over a link (link-in, to note.txt, 0600), the
        // upload takes the folder's owner and its own mode, as a new file does, never the link's target's: the helper's
        // chown/chmod --reference followed the link, and so could pass a setuid bit on to the admin's upload.
        var tree = $"{root}/twin-a";
        await SetUpTreeAsync(api, tree, root);
        Assert.Equal(0, (await FilesAsync(api, "write", tree, "rw", ["", "link-in", Marker], "through\n" + Marker)).Exit);
        Assert.Equal(0, (await FilesAsync(api, "write", tree, "rw", ["", "new.txt", Marker], "fresh\n" + Marker)).Exit);
        var lines = (await TreeAsync(api, tree)).Split('\n');
        string[] Kind(string path) => lines.Single(l => l.EndsWith(" " + path, StringComparison.Ordinal)).Split(' ') is var f ? [f[0], f[2], f[3]] : [];
        Assert.Equal(Kind("./new.txt"), Kind("./link-in"));
        Assert.Equal("600", Kind("./note.txt")[1]);
    }

    [AgentContractFact]
    public Task Puts_a_tar_into_the_container_and_gets_it_back_safely() => EachAsync(async (_, _, api) =>
    {
        const string Text = "kept by the contract\nline two\n";
        var name = $"gbcontract-{_run}.txt";
        await api.PutArchiveAsync(Container, "/tmp", Tar(w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes(Text)),
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            Uid = 65534, Gid = 65534,
        })));
        await using (var back = await api.GetArchiveAsync(Container, $"/tmp/{name}"))
        {
            using var reader = new TarReader(back, leaveOpen: true);
            var entry = await reader.GetNextEntryAsync(copyData: true);
            Assert.NotNull(entry);
            Assert.Equal(name, entry.Name);
            Assert.Equal(Text, await new StreamReader(entry.DataStream!).ReadToEndAsync());
        }
        Assert.Equal(Text, Encoding.UTF8.GetString((await RunAsync(api, ["cat", $"/tmp/{name}"])).Out));
        await RunAsync(api, ["rm", "-f", $"/tmp/{name}"]);

        // Nothing lands outside the folder: not by "..", not by an absolute name, not by a link out.
        foreach (var bad in new[]
                 {
                     Tar(w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../escaped") { DataStream = new MemoryStream("x"u8.ToArray()) })),
                     Tar(w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "/escaped") { DataStream = new MemoryStream("x"u8.ToArray()) })),
                     Tar(w => w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "out") { LinkName = "/etc" })),
                 })
        {
            var refused = await Assert.ThrowsAsync<DockerApiException>(() => api.PutArchiveAsync(Container, "/tmp", bad));
            Assert.Equal(400, refused.Status);
        }
        Assert.Equal(1, (await RunAsync(api, ["sh", "-c", "test -e /escaped || test -L /tmp/out || test -e /tmp/out"])).Exit);
    });

    [AgentContractFact]
    public Task Runs_the_images_health_check() => EachAsync(async (_, _, api) =>
    {
        async Task<JsonObject> HealthAsync() => (JsonObject)JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "gitberth/health"))!;
        await Eventually.UntilAsync(async () => (string?)(await HealthAsync())["Status"] == "healthy", "healthy", TimeSpan.FromSeconds(20));
        try
        {
            await RunAsync(api, ["rm", "-f", "/tmp/healthy"]);
            var sick = await Eventually.UntilAsync(async () => await HealthAsync() is var h && (string?)h["Status"] == "unhealthy" ? h : null, "unhealthy",
                TimeSpan.FromSeconds(20));
            Assert.True((int)sick["FailingStreak"]! >= 2);
            var log = Assert.IsType<JsonArray>(sick["Log"]);
            Assert.InRange(log.Count, 2, 5);
            Assert.Equal(1, (int)log[^1]!["ExitCode"]!);
        }
        finally
        {
            await RunAsync(api, ["touch", "/tmp/healthy"]);
        }
        await Eventually.UntilAsync(async () => (string?)(await HealthAsync())["Status"] == "healthy", "healthy again", TimeSpan.FromSeconds(20));
    });

    [AgentContractFact]
    public Task Reaps_an_orphan_and_keeps_its_key_from_every_other_process() => EachAsync(async (_, _, api) =>
    {
        // The shell ends at once; its child is the agent's to reap when it ends. Reaped, it's gone from /proc (a zombie stays).
        var orphan = Text((await RunAsync(api, ["sh", "-c", "sleep 1 & echo $!; exit 0"])).Out).Trim();
        Assert.Matches(@"^\d+$", orphan);
        await Eventually.UntilAsync(async () => (await RunAsync(api, ["sh", "-c", $"test ! -e /proc/{orphan}"])).Exit == 0, "the orphan to be reaped", TimeSpan.FromSeconds(20));
        var states = Text((await RunAsync(api, ["sh", "-c", "cat /proc/[0-9]*/status 2>/dev/null | grep '^State:'"])).Out);
        Assert.DoesNotContain("zombie", states, StringComparison.OrdinalIgnoreCase);

        // Nowhere in the app's environment, nor any process's but the agent's own, whose value is wiped.
        var app = Text((await RunAsync(api, ["sh", "-c", "tr '\\0' '\\n' < /proc/$(cat /tmp/sample.pid)/environ"])).Out);
        Assert.Contains("GBCONTRACT_GREETING=hi", app);
        Assert.DoesNotContain("GITBERTH_AGENT", app, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, app, StringComparison.Ordinal);
        await using var root = await api.OpenTerminalAsync(Container, ["/bin/sh"], "0", cols: 200, rows: 24);
        var seen = new StringBuilder();
        var reading = PumpAsync(root.Stream, seen);
        // The key's length, not the key, goes in: what's searched for is every process's environment.
        await root.Stream.WriteAsync(Encoding.UTF8.GetBytes(
            "n=$(for f in /proc/[0-9]*/environ; do tr '\\0' '\\n' < $f; done 2>/dev/null | grep -c \"^GITBERTH_AGENT_KEY=.\"); echo \"gb-count-$n\"; exit\n"));
        await reading.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(Said(seen).Contains("gb-count-0", StringComparison.Ordinal), $"The search for the key in every environment said: {Said(seen)}");
    });

    [AgentContractFact]
    public async Task Docker_stop_and_SIGPWR_reach_the_app_as_its_stop_signal_with_its_exit_code()
    {
        var docker = Environment.GetEnvironmentVariable(DockerVariable);
        Assert.False(string.IsNullOrEmpty(docker), $"{DockerVariable} names the Docker engine the agents run on.");
        using var engine = new DockerApi(new GitberthOptions { DataDir = Path.GetTempPath(), DockerHost = docker! });
        foreach (var (image, host) in Agents)
        {
            // docker stop: SIGTERM to the agent, the app's own stop signal to the app; a follow ends with the app, with every
            // line the app wrote and the answer's last chunk, even when its reader was slow just then.
            var stop = $"{host}-stop";
            Assert.StartsWith("gbagent-", stop, StringComparison.Ordinal);
            using (var agent = Api(stop))
            using (var follow = await SlowFollow.StartAsync(stop, DateTime.UtcNow.AddMinutes(-10)))
            {
                var lines = follow.Lines;
                await Eventually.UntilAsync(() => Has(lines, "sample: to stderr"), $"{image}: the follow's first lines");
                // SIGHUP reaches the app as it is (and the follow, still open, brings what it says).
                await engine.SendAsync(HttpMethod.Post, $"containers/{stop}/kill?signal=SIGHUP");
                await Eventually.UntilAsync(() => Has(lines, "sample: got HUP"), $"{image}: SIGHUP's line through the follow", TimeSpan.FromSeconds(20));
                Assert.False(follow.Reading.IsCompleted, $"{image}: the follow ended while the app ran");

                // The stop with the follow's reader taking nothing: the app writes 2 MB (/tmp/burst) and ends. The agent is to
                // wait for the follow then, and says so on its console (which Docker's own follow brings): only then does the
                // reader take again, and it gets it all, and the answer's end.
                Assert.Equal(0, (await RunAsync(agent, ["touch", "/tmp/burst"])).Exit);
                using var dockerLogs = await engine.FollowLogsAsync(stop, DateTime.UtcNow.AddMinutes(-10));
                var consoleLines = new List<RawLine>();
                var consoleReading = ReadLinesAsync(await dockerLogs.Content.ReadAsStreamAsync(), consoleLines);
                follow.Pause();
                var stopping = engine.StopContainerAsync(stop, 10);
                await Eventually.UntilAsync(() => Has(consoleLines, "gitberth-agent: waiting up to 3 s for 1 open follow(s) of the app's logs to end"),
                    $"{image}: the agent to wait for the follow once the app ended", TimeSpan.FromSeconds(20));
                follow.Resume();
                await stopping;
                await consoleReading.WaitAsync(TimeSpan.FromSeconds(20));
                string ended;
                try
                {
                    ended = await follow.Reading.WaitAsync(TimeSpan.FromSeconds(20));
                }
                catch (TimeoutException)
                {
                    // A follow the agent left behind never ends here: the container's network went with it.
                    ended = "never: 20 s after the container stopped, its end (or the connection's) still hadn't come";
                }
                Assert.True(ended == "whole", $"{image}: the follow's answer ended {ended}");
                lock (consoleLines) Assert.Contains(consoleLines, l => l.Text == "gitberth-agent: the app ended: exit code 42");
                lock (lines) Assert.Equal(2000, lines.Count(l => l.Text.StartsWith("sample: burst ", StringComparison.Ordinal)));
                Assert.True(Has(lines, "sample: got USR1"), $"{image}: the follow didn't bring the app's last line");
                Assert.False(Has(lines, "sample: got TERM"), $"{image}: the app got SIGTERM itself");
            }
            Assert.Equal(42, ExitCode(await engine.InspectContainerAsync(stop)));

            // docker kill --signal SIGPWR (LXC's clean shutdown): the same.
            var pwr = $"{host}-pwr";
            Assert.StartsWith("gbagent-", pwr, StringComparison.Ordinal);
            var waiting = engine.WaitContainerAsync(pwr);
            await engine.SendAsync(HttpMethod.Post, $"containers/{pwr}/kill?signal=SIGPWR");
            Assert.Equal(42, await waiting.WaitAsync(TimeSpan.FromSeconds(30)));
            var console = LogStream.Text(await engine.ContainerLogsAsync(pwr, 50), tty: false);
            Assert.Contains("sample: got USR1", console);
            Assert.Contains("gitberth-agent: the app ended: exit code 42", console);
        }
    }

    // ---- M6a1: the release step, and logs until ----

    /// <summary>
    /// The release step's agents: "ok=host fail=host exit=host health=host", started with run --release 7 (their run.json has a
    /// release command; the fail and exit ones' exits 3), the exit one with --release-wait 3 as well, so that nothing stops
    /// it; the health one's run.json has a health check too, and its release command runs for 10 minutes.
    /// </summary>
    public const string ReleaseVariable = "GITBERTH_AGENT_CONTRACT_RELEASE";

    private static string? ReleaseHost(string which) =>
        (Environment.GetEnvironmentVariable(ReleaseVariable) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == which)?[1];

    private static async Task<JsonNode> ReleaseAsync(DockerApi api, long from = 0) =>
        JsonNode.Parse(await api.SendAsync(HttpMethod.Get, $"gitberth/release?from={from}"))!;

    private static string Output(JsonNode release) => Encoding.UTF8.GetString(Convert.FromBase64String((string?)release["Output"] ?? ""));

    [AgentContractFact]
    public async Task Runs_a_deploys_release_command_once_before_the_app_and_keeps_its_output_out_of_the_apps_logs()
    {
        var host = ReleaseHost("ok");
        Assert.False(string.IsNullOrEmpty(host), $"{ReleaseVariable} names the release step's agents.");
        using var api = Api(host!);
        var release = await Eventually.UntilAsync(async () => await ReleaseAsync(api) is var r && (string?)r["State"] != "running" ? r : null, "the release command's end");
        Assert.Equal(("succeeded", 0, 7), ((string?)release["State"], (int?)release["ExitCode"], (int?)release["Deployment"]));
        // As the app's user, in its folder, with the container's variables; its stderr too.
        Assert.Contains("release ran as 65534 in /srv/sample with hi", Output(release));
        Assert.Contains("release to stderr", Output(release));
        // Then the app: it answers, and its logs have its own lines, none of the release's.
        var logs = await Eventually.UntilAsync(async () => LogStream.Text(await api.ContainerLogsAsync(Container, 100), tty: false) is var text
            && text.Contains("sample: hello", StringComparison.Ordinal) ? text : null, "the app's first lines");
        Assert.DoesNotContain("release ran", logs);
        using (var tcp = new TcpClient())
            await tcp.ConnectAsync(host!, 8080);
        Assert.Equal("7\n", Text((await RunAsync(api, ["cat", "/.gitberth/release-done"])).Out));

        // A restart of the container (the server's boot, a person's Restart) doesn't run it again.
        var docker = Environment.GetEnvironmentVariable(DockerVariable);
        Assert.False(string.IsNullOrEmpty(docker), $"{DockerVariable} names the Docker engine the agents run on.");
        using var engine = new DockerApi(new GitberthOptions { DataDir = Path.GetTempPath(), DockerHost = docker! });
        await engine.SendAsync(HttpMethod.Post, $"containers/{host}/restart?t=10");
        var again = await Eventually.UntilAsync(async () =>
        {
            try
            {
                using var restarted = Api(host!);
                return await ReleaseAsync(restarted) is var r && (string?)r["State"] == "ran" ? r : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or DockerApiException)
            {
                return null;
            }
        }, "the restarted agent to say its release ran before", TimeSpan.FromSeconds(30));
        Assert.Equal(7, (int?)again["Deployment"]);
        using var after = Api(host!);
        Assert.Equal("ran\n", Text((await RunAsync(after, ["cat", "/tmp/release-count"])).Out));
    }

    [AgentContractFact]
    public async Task While_its_release_command_runs_an_agent_whose_image_has_a_health_check_says_it_is_starting()
    {
        // Never "no health check" (a 404), which Gitberth's look at the apps' health would take for an image without one.
        var host = ReleaseHost("health");
        Assert.False(string.IsNullOrEmpty(host), $"{ReleaseVariable} names the release step's agents.");
        using var api = Api(host!);
        Assert.Equal("running", (string?)(await ReleaseAsync(api))["State"]);

        var health = JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "gitberth/health"))!;

        Assert.Equal(("starting", 0, 0), ((string?)health["Status"], (int?)health["FailingStreak"], health["Log"]!.AsArray().Count));
        Assert.Equal("running", (string?)(await ReleaseAsync(api))["State"]);
    }

    [AgentContractFact]
    public async Task A_release_command_that_fails_leaves_the_app_unstarted_until_its_container_is_stopped()
    {
        var host = ReleaseHost("fail");
        Assert.False(string.IsNullOrEmpty(host), $"{ReleaseVariable} names the release step's agents.");
        using var api = Api(host!);
        var release = await Eventually.UntilAsync(async () => await ReleaseAsync(api) is var r && (string?)r["State"] != "running" ? r : null, "the release command's end");
        Assert.Equal(("failed", 3), ((string?)release["State"], (int?)release["ExitCode"]));
        Assert.Equal("cannot migrate\n", Output(release));
        // Read on from where it ended: nothing more.
        Assert.Equal("", Output(await ReleaseAsync(api, (long)release["Next"]!)));
        // The app never started: no lines, nothing on its port; the agent still answers, so the deploy reads why.
        Assert.Equal("", LogStream.Text(await api.ContainerLogsAsync(Container, 100), tty: false));
        using (var tcp = new TcpClient())
            await Assert.ThrowsAnyAsync<SocketException>(() => tcp.ConnectAsync(host!, 8080));
        Assert.Equal("OK", await api.SendAsync(HttpMethod.Get, "_ping"));

        // Stopped (the deploy puts the old container back): it ends with the release command's exit code.
        var docker = Environment.GetEnvironmentVariable(DockerVariable);
        using var engine = new DockerApi(new GitberthOptions { DataDir = Path.GetTempPath(), DockerHost = docker! });
        var waiting = engine.WaitContainerAsync(host!);
        await engine.SendAsync(HttpMethod.Post, $"containers/{host}/kill?signal=SIGPWR");
        Assert.Equal(3, await waiting.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("gitberth-agent: the release command failed (exit code 3): the app isn't started", LogStream.Text(await engine.ContainerLogsAsync(host!, 50), tty: false));
    }

    [AgentContractFact]
    public async Task A_release_command_that_fails_with_nothing_to_stop_its_container_ends_the_agent_after_its_wait()
    {
        // A start no deploy follows (a person's Start, the server's boot during a release): its wait (3 s here, 2 minutes
        // unless said) passes, the agent ends with the release command's exit code, and the container stops, as it shows.
        var host = ReleaseHost("exit");
        Assert.False(string.IsNullOrEmpty(host), $"{ReleaseVariable} names the release step's agents.");
        var docker = Environment.GetEnvironmentVariable(DockerVariable);
        Assert.False(string.IsNullOrEmpty(docker), $"{DockerVariable} names the Docker engine the agents run on.");
        using var engine = new DockerApi(new GitberthOptions { DataDir = Path.GetTempPath(), DockerHost = docker! });

        Assert.Equal(3, await engine.WaitContainerAsync(host!).WaitAsync(TimeSpan.FromSeconds(60)));
        var console = LogStream.Text(await engine.ContainerLogsAsync(host!, 50), tty: false);
        Assert.Contains("gitberth-agent: the release command failed (exit code 3): the app isn't started", console);
        Assert.Contains("gitberth-agent: nothing stopped the container within 3 s: the agent ends, and the container with it", console);
        Assert.DoesNotContain("sample: hello", console);
    }

    [AgentContractFact]
    public Task Gives_the_apps_logs_until_a_time_and_ends_a_follow_there() => EachAsync(async (_, host, api) =>
    {
        // Two lines one after the other (the app says "got HUP" on SIGHUP): only the first is until the time between them.
        async Task<List<DateTime>> HupsAsync()
        {
            var lines = new List<RawLine>();
            new LogFrames(tty: false).Push(await RawLogsAsync(host, "timestamps=1&tail=all"), lines);
            return [.. lines.Where(l => l.Text == "sample: got HUP").Select(l => l.Time)];
        }
        var before = (await HupsAsync()).Count;
        await RunAsync(api, ["sh", "-c", "kill -HUP $(cat /tmp/sample.pid)"]);
        await Eventually.UntilAsync(async () => (await HupsAsync()).Count == before + 1, "the first HUP's line");
        await RunAsync(api, ["sh", "-c", "kill -HUP $(cat /tmp/sample.pid)"]);
        await Eventually.UntilAsync(async () => (await HupsAsync()).Count == before + 2, "the second HUP's line");
        var hups = await HupsAsync();
        var (first, second) = (hups[^2], hups[^1]);
        Assert.True(second > first, $"{second:O} isn't after {first:O}");
        var until = first + (second - first) / 2;
        Assert.Equal(["sample: got HUP"], Lines(LogStream.Text(await RawLogsAsync(host, $"since={Seconds(first)}&until={Seconds(until)}"), tty: false)));

        // A follow whose until is a moment ahead ends by itself once it's passed, while the app runs on.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await RawLogsAsync(host, $"follow=1&tail=0&until={Seconds(DateTime.UtcNow.AddSeconds(2))}").WaitAsync(TimeSpan.FromSeconds(20));
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        Assert.Equal("OK", await api.SendAsync(HttpMethod.Get, "_ping"));
    });

    // ---- M6d1: a restore's held container, and a save's paused copy ----

    /// <summary>The held agent's host: started with run --hold (a restore's new container), with the sample's run.json.</summary>
    public const string HoldVariable = "GITBERTH_AGENT_CONTRACT_HOLD";

    [AgentContractFact]
    public async Task A_held_agent_answers_but_starts_its_app_only_once_its_data_is_back_and_at_once_after_a_restart()
    {
        var host = Environment.GetEnvironmentVariable(HoldVariable);
        Assert.False(string.IsNullOrEmpty(host), $"{HoldVariable} names the held agent.");
        using var api = Api(host!);
        // It answers (a restore puts the data back through it), and nothing of the app runs: no lines, nothing on its port.
        // (The run said it's held before the contract began: its hold lasts an hour.)
        Assert.Equal("OK", await api.SendAsync(HttpMethod.Get, "_ping"));
        Assert.Equal("", LogStream.Text(await api.ContainerLogsAsync(Container, 100), tty: false));
        using (var tcp = new TcpClient())
            await Assert.ThrowsAnyAsync<SocketException>(() => tcp.ConnectAsync(host!, 8080));

        // Its data goes back (a folder of the test's), then POST /gitberth/start: the app starts, and finds it.
        await api.PutArchiveAsync(Container, "/tmp", Tar(w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "restored.txt")
        {
            DataStream = new MemoryStream("back\n"u8.ToArray()), Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
        })));
        // Never through an archive: the agent's own folder isn't offered.
        await Assert.ThrowsAsync<DockerApiException>(() => api.PutArchiveAsync(Container, "/.gitberth", Tar(w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "hold-done")
        {
            DataStream = new MemoryStream("restored\n"u8.ToArray()), Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))));
        await api.SendAsync(HttpMethod.Post, "gitberth/start");
        await Eventually.UntilAsync(async () => LogStream.Text(await api.ContainerLogsAsync(Container, 100), tty: false).Contains("sample: hello", StringComparison.Ordinal)
            ? "started" : null, "the held app to start once hold-done is there");
        await Eventually.UntilAsync(async () =>
        {
            using var tcp = new TcpClient();
            try
            {
                await tcp.ConnectAsync(host!, 8080);
                return "open";
            }
            catch (SocketException)
            {
                return null;
            }
        }, "the held app's port to open");
        Assert.Equal("back\n", Text((await RunAsync(api, ["cat", "/tmp/restored.txt"])).Out));

        // A restart (the server's boot) starts it at once: it isn't held again.
        var docker = Environment.GetEnvironmentVariable(DockerVariable);
        Assert.False(string.IsNullOrEmpty(docker), $"{DockerVariable} names the Docker engine the agents run on.");
        using var engine = new DockerApi(new GitberthOptions { DataDir = Path.GetTempPath(), DockerHost = docker! });
        await engine.SendAsync(HttpMethod.Post, $"containers/{host}/restart?t=10");
        var console = await Eventually.UntilAsync(async () => LogStream.Text(await engine.ContainerLogsAsync(host!, 200), tty: false) is var text
            && text.Split("gitberth-agent: the app started").Length == 3 ? text : null, "the restarted agent to start its app again", TimeSpan.FromSeconds(30));
        Assert.Equal(2, console.Split("gitberth-agent: held:").Length);
    }

    [AgentContractFact]
    public async Task A_copy_with_pause_comes_back_whole_and_leaves_no_process_of_the_app_stopped()
    {
        await EachAsync(async (_, host, api) =>
        {
            using var copy = new MemoryStream();
            await using (var tar = await api.GetArchiveAsync(Container, "/sample", pauseApp: true))
                await tar.CopyToAsync(copy);
            copy.Position = 0;
            var names = new List<string>();
            using (var reader = new TarReader(copy))
                while (await reader.GetNextEntryAsync() is { } entry) names.Add(entry.Name);
            Assert.Contains("sample/app.sh", names);
            // Every process goes on: none is left stopped (T) by the pause.
            var states = Text((await RunAsync(api, ["sh", "-c", "for f in /proc/[0-9]*/stat; do cut -d' ' -f3 \"$f\" 2>/dev/null; done"])).Out);
            Assert.DoesNotContain("T", states.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, 8080);
        });
    }

    private static string Seconds(DateTime at)
    {
        var ticks = (at - DateTime.UnixEpoch).Ticks;
        return $"{ticks / TimeSpan.TicksPerSecond}.{ticks % TimeSpan.TicksPerSecond * 100:D9}";
    }

    // ---- Helpers ----

    private static int ExitCode(JsonObject? inspect) => (int?)inspect?["State"]?["ExitCode"] ?? -1;

    // A command run through the agent: its exit code, stdout and stderr (trimmed, as DockerApi gives it).
    private static async Task<(int Exit, byte[] Out, string Err)> RunAsync(DockerApi api, IReadOnlyList<string> command, byte[]? stdin = null,
        Dictionary<string, string>? env = null)
    {
        using var stdout = new MemoryStream();
        var ran = await api.ExecAsync(Container, command, env, stdin is null ? null : new MemoryStream(stdin), stdout);
        return (ran.ExitCode, stdout.ToArray(), ran.StdErr);
    }

    private static Task<(int Exit, byte[] Out, string Err)> FilesAsync(DockerApi api, string op, string mount, string mode, params string[] args) =>
        FilesAsync(api, op, mount, mode, args, null);

    private static Task<(int Exit, byte[] Out, string Err)> FilesAsync(DockerApi api, string op, string mount, string mode, string[] args, string? input) =>
        RunAsync(api, [Agent, "files", op, mount, mode, .. args], input is null ? null : Encoding.UTF8.GetBytes(input));

    // The helper script as AppFiles runs it, with the volume's path where the helper has /mnt or /w.
    private static Task<(int Exit, byte[] Out, string Err)> ScriptAsync(DockerApi api, string script, string vol, string[] args, string? input = null) =>
        RunAsync(api, ["/bin/sh", "-c", script.Replace("r=/mnt; ", $"r={vol}; ").Replace("r=/w; ", $"r={vol}; "), "sh", .. args],
            input is null ? null : Encoding.UTF8.GetBytes(input));

    // The test's tree, made anew as the sample's user: files, folders, a hidden one, links in, out, absolute and dangling.
    private static async Task SetUpTreeAsync(DockerApi api, string vol, string root)
    {
        var made = await RunAsync(api, ["sh", "-c",
            "set -e; rm -rf \"$1\"; mkdir -p \"$1/sub/deeper\" \"$2/outside\" \"$1/sp ace\"; cd \"$1\"; printf 'hello\\n' > note.txt; chmod 600 note.txt; " +
            "printf 'big' > big.bin; head -c 2048 /dev/zero > zeros.bin; printf x > sub/a; printf y > sub/deeper/b; printf z > 'sp ace/f'; touch .hidden; " +
            "printf secret > \"$2/outside/secret\"; ln -s note.txt link-in; ln -s ../outside link-out; ln -s /etc/passwd link-abs; ln -s missing dangling",
            "sh", vol, root]);
        Assert.True(made.Exit == 0, $"The test's tree wasn't made: {made.Err}");
    }

    // A tree as text to compare: every entry's type, size, mode, owner and link, by path (not times).
    private static async Task<string> TreeAsync(DockerApi api, string vol) =>
        Text((await RunAsync(api, ["sh", "-c", "cd \"$1\" && find . -mindepth 1 -printf '%y %s %m %U:%G %l %p\\n' | sort", "sh", vol])).Out);

    private static async Task<List<(string Name, TarEntryType Type, string Mode, int Uid, int Gid, string Link, string Content)>> TarEntriesAsync(byte[] gz)
    {
        var entries = new List<(string, TarEntryType, string, int, int, string, string)>();
        await using var gzip = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        while (await reader.GetNextEntryAsync(copyData: true) is { } e)
        {
            var content = e.DataStream is { } data ? await new StreamReader(data).ReadToEndAsync() : "";
            var type = e.EntryType is TarEntryType.V7RegularFile ? TarEntryType.RegularFile : e.EntryType;
            entries.Add((e.Name, type, Convert.ToString((int)e.Mode, 8), e.Uid, e.Gid, e.LinkName ?? "", content));
        }
        return entries;
    }

    private static MemoryStream Tar(Action<TarWriter> write)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true)) write(writer);
        tar.Position = 0;
        return tar;
    }

    // GET containers/app/logs with other parameters, as raw bytes.
    private static async Task<byte[]> RawLogsAsync(string host, string query, bool stderr = true)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://{host}:{DockerApi.AgentPort}/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        return await http.GetByteArrayAsync($"v1.47/containers/{Container}/logs?stdout=1&stderr={(stderr ? 1 : 0)}&{query}");
    }

    // The hijack's request written by hand as DockerApi.HijackAsync writes it (with the authorization line given): the
    // answer's status and its body.
    private static async Task<(int Status, string Body)> HijackHeadAsync(string host, string authorization)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, DockerApi.AgentPort);
        var stream = tcp.GetStream();
        var json = "{\"Detach\":false,\"Tty\":false}"u8.ToArray();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /v1.47/exec/0123/start HTTP/1.1\r\nHost: docker\r\nUser-Agent: Gitberth\r\n{authorization}" +
            $"Content-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"));
        await stream.WriteAsync(json);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var status = int.Parse((await reader.ReadLineAsync())!.Split(' ')[1]);
        var length = 0;
        while (await reader.ReadLineAsync() is { Length: > 0 } line)
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
        var body = new char[length];
        await reader.ReadBlockAsync(body);
        return (status, new string(body));
    }

    private static Task ReadLinesAsync(Stream body, List<RawLine> into) => Task.Run(async () =>
    {
        var frames = new LogFrames(tty: false);
        var buffer = new byte[16 * 1024];
        var lines = new List<RawLine>();
        try
        {
            int n;
            while ((n = await body.ReadAsync(buffer)) > 0)
            {
                frames.Push(buffer.AsSpan(0, n), lines);
                lock (into) into.AddRange(lines);
                lines.Clear();
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
        {
        }
    });

    /// <summary>
    /// A follow of the app's logs (as LogCollector's, stamps and all) whose reader can stop taking for a while, on a
    /// connection with a small receive buffer, so the agent's sending waits on it meanwhile; and how its answer ended:
    /// "whole" (its last chunk came), or why not.
    /// </summary>
    private sealed class SlowFollow : IDisposable
    {
        private readonly HttpClient _http;
        private volatile TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private SlowFollow(string host)
        {
            _go.SetResult();
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (context, ct) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096, NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(context.DnsEndPoint, ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
            };
            _http = new HttpClient(handler) { BaseAddress = new Uri($"http://{host}:{DockerApi.AgentPort}/"), Timeout = Timeout.InfiniteTimeSpan };
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        }

        public List<RawLine> Lines { get; } = [];

        public Task<string> Reading { get; private set; } = Task.FromResult("");

        public static async Task<SlowFollow> StartAsync(string host, DateTime since)
        {
            var follow = new SlowFollow(host);
            var ticks = (since - DateTime.UnixEpoch).Ticks;
            var response = await follow._http.GetAsync(
                $"v1.47/containers/{Container}/logs?follow=1&stdout=1&stderr=1&timestamps=1&since={ticks / TimeSpan.TicksPerSecond}.{ticks % TimeSpan.TicksPerSecond * 100:D9}",
                HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            follow.Reading = follow.ReadAsync(response);
            return follow;
        }

        public void Pause() => _go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Resume() => _go.TrySetResult();

        private async Task<string> ReadAsync(HttpResponseMessage response)
        {
            using (response)
            {
                var frames = new LogFrames(tty: false);
                var buffer = new byte[16 * 1024];
                var lines = new List<RawLine>();
                try
                {
                    await using var body = await response.Content.ReadAsStreamAsync();
                    while (true)
                    {
                        await _go.Task;
                        var n = await body.ReadAsync(buffer);
                        if (n == 0) return "whole";
                        frames.Push(buffer.AsSpan(0, n), lines);
                        lock (Lines) Lines.AddRange(lines);
                        lines.Clear();
                    }
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    return $"cut short: {ex.Message}";
                }
            }
        }

        public void Dispose() => _http.Dispose();
    }

    private static Task PumpAsync(Stream from, StringBuilder into) => Task.Run(async () =>
    {
        var buffer = new byte[4096];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer)) > 0)
                lock (into) into.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    });

    private static string Said(StringBuilder seen)
    {
        lock (seen) return seen.ToString();
    }

    private static bool Has(List<RawLine> lines, string text)
    {
        lock (lines) return lines.Any(l => l.Text == text);
    }

    private static RawLine Line(List<RawLine> lines, string text)
    {
        lock (lines) return lines.First(l => l.Text == text);
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static List<string> Lines(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
}
