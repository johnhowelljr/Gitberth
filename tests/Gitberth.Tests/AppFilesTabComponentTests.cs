using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Docker;
using Gitberth.Workbench;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// An app's Files tab as someone uses it: its volumes and host folders, a folder opened and left by its crumbs, a file
/// edited and saved, a folder made, a file renamed and deleted, files downloaded and uploaded; a database's volume changed
/// only after asking; and what it says when Docker can't say what's mounted, a file can't be edited, or a change fails.
/// The files helper runs as Docker runs it: its container's create, start and removal and its exec by the Engine API, and
/// the exec's output over a connection of its own (<see cref="FilesHelper"/>).
/// </summary>
public sealed class AppFilesTabComponentTests
{
    [Fact]
    public async Task A_volume_is_browsed_and_its_files_edited_made_renamed_and_deleted()
    {
        await using var page = new PageRig();
        await using var helper = new FilesHelper(page);
        helper.Mount("gb-orb");
        var cut = await ShownAsync(page, "gb-orb");

        // The read-only host folder comes first: nothing can change it here.
        Assert.Equal(["/config · host folder /srv/gb-orb/config · read-only", "/data · volume gb-orb-data"], cut.FindAll("#gb-files-mount option").Select(o => o.TextContent));
        Assert.Empty(cut.FindAll("#gb-files-zone"));
        Assert.Empty(cut.FindAll("button[aria-label^='Rename']"));
        await cut.Find("#gb-files-mount").ChangeToAsync("1");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-files-row[data-name=logs]")), Wait);
        Assert.Equal(["logs", "big.bin", "binary.dat", "current", "fifo", "settings.json"], Names(cut));
        Assert.Equal("A link to /etc/orb", cut.Find(".gb-files-row[data-name=current] .gb-ellipsis").GetAttribute("data-tip-text"));
        Assert.Empty(cut.FindAll("button[aria-label='Edit big.bin']"));

        // Into logs, and back by the crumb.
        await PageRig.Button(cut.Find(".gb-files-row[data-name=logs]"), "logs").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(["app.log"], Names(cut)), Wait);
        Assert.Equal(["/data", "logs"], cut.FindAll(".gb-crumb").Select(c => c.TextContent));
        await cut.FindAll(".gb-crumb")[1].ClickAsync(new MouseEventArgs());
        await cut.FindAll(".gb-crumb")[0].ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Contains("settings.json", Names(cut)), Wait);
        await PageRig.Button(cut, "Refresh").PressAsync();

        // Downloads: the folder, a file, a folder of it.
        await PageRig.Button(cut, "Download folder").PressAsync();
        await cut.Find("button[aria-label='Download settings.json']").ClickAsync(new MouseEventArgs());
        await cut.Find("button[aria-label='Download logs as a .tar.gz']").ClickAsync(new MouseEventArgs());
        Assert.Equal(3, page.JSInterop.Invocations.Count(i => i.Identifier == "gitberthFiles.download"));

        // Edited, saved, closed; a file that isn't text says so.
        await cut.Find("button[aria-label='Edit settings.json']").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal("{\"mode\":\"demo\"}", cut.Find("#gb-files-text").GetAttribute("value") ?? cut.Find("#gb-files-text").TextContent), Wait);
        await cut.Find("#gb-files-text").TypeAsync("{\"mode\":\"live\"}");
        await PageRig.Button(cut.Find("#gb-files-editor"), "Save").PressAsync();
        Assert.Equal((Severity.Success, "Saved settings.json."), page.Said[^1]);
        Assert.Contains("write /settings.json {\"mode\":\"live\"}", helper.Changes);
        await PageRig.Button(cut.Find("#gb-files-editor"), "Close").PressAsync();
        Assert.Empty(cut.FindAll("#gb-files-editor"));
        await cut.Find("button[aria-label='Edit binary.dat']").ClickAsync(new MouseEventArgs());
        Assert.Equal((Severity.Warning, "It isn't a text file: download it instead."), page.Said[^1]);

        // A folder made (a name that won't do first), a file renamed, another deleted after asking.
        var made = PageRig.Button(cut, "New folder").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-file-name")), Wait);
        await DialogButton(page, "OK").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Give it a name.", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await page.Layer.Find("#gb-file-name").TypeAsync("cache");
        await page.Layer.Find("#gb-file-name").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await made.WaitAsync(Wait);
        Assert.Equal((Severity.Success, "Made the folder cache."), page.Said[^1]);
        var renamed = cut.Find("button[aria-label='Rename settings.json']").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Equal("settings.json", page.Layer.Find("#gb-file-name").GetAttribute("value")), Wait);
        await page.Layer.Find("#gb-file-name").TypeAsync("config.json");
        await DialogButton(page, "OK").PressAsync();
        await renamed.WaitAsync(Wait);
        Assert.Equal((Severity.Success, "Renamed settings.json to config.json."), page.Said[^1]);
        await AnswerAsync(page, cut.Find("button[aria-label='Delete fifo']"), "This deletes fifo from /data for good", "Delete");
        Assert.Equal((Severity.Success, "Deleted fifo."), page.Said[^1]);
        // Asked, and left alone.
        await AnswerAsync(page, cut.Find("button[aria-label='Delete logs']"), "the folder logs and everything in it", "Cancel");
        Assert.DoesNotContain(helper.Changes, c => c.StartsWith("delete /logs", StringComparison.Ordinal));
        // A new folder's dialog cancelled: nothing made.
        var cancelled = PageRig.Button(cut, "New folder").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-file-name")), Wait);
        await DialogButton(page, "Cancel").PressAsync();
        await cancelled.WaitAsync(Wait);
        Assert.Equal(["write /settings.json {\"mode\":\"live\"}", "folder /cache", "rename /settings.json config.json", "delete /fifo"], helper.Changes);
    }

    [Fact]
    public async Task Files_are_uploaded_by_the_page_and_what_came_of_each_is_said()
    {
        await using var page = new PageRig();
        await using var helper = new FilesHelper(page);
        helper.Mount("gb-orb");
        var cut = await ShownAsync(page, "gb-orb");
        await cut.Find("#gb-files-mount").ChangeToAsync("1");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#gb-files-zone")), Wait);

        await PageRig.Button(cut, "Choose files").PressAsync();
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberthFiles.pick");
        var url = await cut.InvokeAsync(() => cut.Instance.UploadUrl());
        Assert.StartsWith(FileEndpoints.UploadPath.TrimStart('/') + "?ticket=", url);
        cut.WaitForAssertion(() => Assert.Contains("Uploading…", cut.Find("#gb-files-zone").TextContent), Wait);

        await cut.InvokeAsync(() => cut.Instance.Uploaded(false, 0, ""));
        Assert.Equal((Severity.Error, "The upload didn't reach Gitberth."), page.Said[^1]);
        await cut.InvokeAsync(() => cut.Instance.Uploaded(false, 413, """{"title":"Too large"}"""));
        Assert.Equal((Severity.Error, "The upload failed (413)."), page.Said[^1]);
        await cut.InvokeAsync(() => cut.Instance.Uploaded(false, 400, "There's no room left on the volume."));
        Assert.Equal((Severity.Error, "There's no room left on the volume."), page.Said[^1]);
        await cut.InvokeAsync(() => cut.Instance.Uploaded(true, 200, """{"uploaded":["Uploaded a.txt (1 KiB)."],"refused":["b.exe: it's a folder there."]}"""));
        Assert.Equal(["Uploaded a.txt (1 KiB).", "b.exe: it's a folder there."], page.Snacks.TakeLast(2));
        await cut.InvokeAsync(() => cut.Instance.Uploaded(true, 200, """{"uploaded":["a","b"],"refused":[]}"""));
        Assert.Equal((Severity.Success, "Uploaded 2 files."), page.Said[^1]);
        await cut.InvokeAsync(() => cut.Instance.Uploaded(true, 200, "not json"));
        Assert.Equal((Severity.Success, "Uploaded."), page.Said[^1]);
    }

    [Fact]
    public async Task A_databases_volume_is_changed_only_after_asking()
    {
        await using var page = new PageRig();
        await using var helper = new FilesHelper(page);
        helper.Mount("postgres", volume: "pgdata", target: "/var/lib/postgresql/data");
        page.Rig.Engine.SetRunning("postgres", DateTime.UtcNow.AddHours(-1));
        var cut = await ShownAsync(page, "postgres");
        Assert.Contains("A database's files", PageRig.Text(cut.Find("#gb-files-card .gb-banner")));
        await cut.Find("#gb-files-mount").ChangeToAsync("1");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-files-row[data-name=settings\\.json]")), Wait);

        // Asked, and refused: nothing changes.
        var made = PageRig.Button(cut, "New folder").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-file-name")), Wait);
        await page.Layer.Find("#gb-file-name").TypeAsync("dump");
        await DialogButton(page, "OK").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Make a folder in a database's volume?", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await DialogButton(page, "Cancel").PressAsync();
        await made.WaitAsync(Wait);
        Assert.Empty(helper.Changes);

        // Asked, and gone ahead with.
        await cut.Find("button[aria-label='Edit settings.json']").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#gb-files-editor")), Wait);
        await AnswerAsync(page, PageRig.Button(cut.Find("#gb-files-editor"), "Save"), "Save the file in a database's volume?", "Go ahead");
        Assert.Equal((Severity.Success, "Saved settings.json."), page.Said[^1]);
    }

    [Fact]
    public async Task What_the_tab_says_when_docker_or_the_browser_fails_it()
    {
        await using var page = new PageRig();
        await using var helper = new FilesHelper(page);
        helper.Mount("gb-orb");
        page.JSInterop.SetupVoid("gitberthFiles.bind", _ => true).SetException(new JSException("The page's script isn't loaded."));
        page.JSInterop.SetupVoid("gitberthFiles.download", _ => true).SetException(new JSException("Downloads are blocked."));
        page.JSInterop.SetupVoid("gitberthFiles.pick", _ => true).SetException(new JSException("The picker is gone."));
        page.JSInterop.SetupVoid("gitberthFiles.unbind", _ => true).SetException(new JSException("Already gone."));
        var cut = await ShownAsync(page, "gb-orb", services: ["web", "worker"]);
        await cut.Find("#gb-files-mount").ChangeToAsync("1");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#gb-files-zone")), Wait);

        // The browser refuses a download, and the file picker: the download says why.
        await PageRig.Button(cut, "Download folder").PressAsync();
        Assert.Equal((Severity.Error, "Downloads are blocked."), page.Said[^1]);
        await PageRig.Button(cut, "Choose files").PressAsync();

        // A folder with more than the tab lists: said under it.
        await PageRig.Button(cut.Find(".gb-files-row[data-name=logs]"), "logs").PressAsync();
        helper.Many = true;
        await PageRig.Button(cut, "Refresh").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains($"Only the first {AppFiles.MaxEntries} entries are shown", cut.Find("#gb-files-card").TextContent), Wait);
        helper.Many = false;

        // The helper can't be reached: the change says why.
        await helper.StopAsync();
        var made = PageRig.Button(cut, "New folder").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-file-name")), Wait);
        await page.Layer.Find("#gb-file-name").TypeAsync("cache");
        await DialogButton(page, "OK").PressAsync();
        await made.WaitAsync(Wait);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);

        // Another service (a Compose app's): Docker can't say what it mounts.
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/containers/gb-orb/json", StringComparison.Ordinal)
            ? Task.FromException(new HttpRequestException("Docker isn't answering.")) : Task.CompletedTask;
        await cut.FindAll(".gb-files-bar .gb-seg-btn").Single(b => PageRig.Text(b) == "worker").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Docker couldn't say what gb-orb mounts: Docker isn't answering.", PageRig.Text(cut.Find("#gb-files-card .gb-empty"))), Wait);
        page.Rig.Engine.BeforeRequest = null;

        // An app without a container: said.
        await page.Rig.AddAsync(new Gitberth.Data.AppDefinition { Name = "ghost", Slug = "ghost", Container = "ghost", Source = AppSource.Existing });
        var ghost = await ShownAsync(page, "ghost");
        Assert.Equal("ghost has no container now.", ghost.Find("#gb-files-card .gb-empty p").TextContent.Trim());
    }

    [Fact]
    public async Task The_tab_starts_one_helper_for_each_volume_it_looks_at_and_they_go_as_it_closes()
    {
        await using var page = new PageRig();
        await using var helper = new FilesHelper(page);
        helper.Mount("gb-orb");
        var cut = await ShownAsync(page, "gb-orb");

        // The read-only folder first, then the volume: into a folder and back, a file edited and saved, a download.
        await cut.Find("#gb-files-mount").ChangeToAsync("1");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-files-row[data-name=logs]")), Wait);
        await PageRig.Button(cut.Find(".gb-files-row[data-name=logs]"), "logs").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(["app.log"], Names(cut)), Wait);
        await cut.FindAll(".gb-crumb")[0].ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Contains("settings.json", Names(cut)), Wait);
        await cut.Find("button[aria-label='Edit settings.json']").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#gb-files-editor")), Wait);
        await PageRig.Button(cut.Find("#gb-files-editor"), "Save").PressAsync();
        Assert.Equal((Severity.Success, "Saved settings.json."), page.Said[^1]);
        await cut.Find("button[aria-label='Download settings.json']").ClickAsync(new MouseEventArgs());

        // One helper each, however many looks and changes: none removed while the tab is open.
        Assert.Equal(2, helper.Made.Count);
        Assert.Empty(helper.Removed);

        // The tab closes (the page moved to another tab, or its circuit ended): both go with it.
        await page.DisposeComponentsAsync();
        Assert.Equal(helper.Made.Order(StringComparer.Ordinal), helper.Removed.Order(StringComparer.Ordinal));
    }

    // ---- helpers ----

    private static List<string> Names(IRenderedComponent<AppFilesTab> cut) =>
        cut.FindAll(".gb-files-row[data-name]").Select(r => r.GetAttribute("data-name")!).ToList();

    [Fact]
    public async Task A_container_that_reaches_the_host_has_its_files_for_owners_and_admins_only()
    {
        // A host folder in a container (any: Docker's socket, /, Gitberth's data): its Files tab reached the host for a
        // Developer (the security review of 2026-12-21, RG finding 1). An Owner or Admin still browses it.
        await using var page = new PageRig();
        await using var helper = new FilesHelper(page);
        helper.Mount("gb-orb");
        var view = await page.Rig.Catalog.GetAsync("gb-orb", "10.1.1.80") ?? throw new InvalidOperationException("No app gb-orb.");

        var developer = page.Show<AppFilesTab>(p => p.Add(x => x.View, view).AddCascadingValue(new Gitberth.Security.Who(6, "dev", Gitberth.Data.UserRole.Developer)));
        developer.WaitForAssertion(() => Assert.NotEmpty(developer.FindAll("#gb-files-card .gb-empty")), Wait);
        Assert.Equal("Owners and Admins only", developer.Find("#gb-files-card .gb-empty-title").TextContent.Trim());
        Assert.EndsWith("has access to the host (the host folder /srv/gb-orb/config, read-only): only an Owner or Admin can open its files.",
            developer.Find("#gb-files-card .gb-empty p").TextContent.Trim());
        Assert.Empty(developer.FindAll("#gb-files-mount"));
        Assert.Empty(helper.Made);

        var admin = page.Show<AppFilesTab>(p => p.Add(x => x.View, view).AddCascadingValue(new Gitberth.Security.Who(2, "ada", Gitberth.Data.UserRole.Admin)));
        admin.WaitForAssertion(() => Assert.Equal(["/config · host folder /srv/gb-orb/config · read-only", "/data · volume gb-orb-data"],
            admin.FindAll("#gb-files-mount option").Select(o => o.TextContent)), Wait);
    }

    private static async Task<IRenderedComponent<AppFilesTab>> ShownAsync(PageRig page, string key, IReadOnlyList<string>? services = null)
    {
        var view = await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");
        var cut = page.Show<AppFilesTab>(p => p.Add(x => x.View, view).Add(x => x.Services, services ?? []));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#gb-files-card")), Wait);
        return cut;
    }

    /// <summary>
    /// The files helper as Docker runs it for AppFiles: Gitberth's own image (its CLI says which), the helper container's
    /// create, start and removal, its exec made and its exit code read (the Engine API, through HostEngine), and the exec's
    /// output streamed over a hijacked connection of its own, on a loopback port DockerApi dials. Each script is answered
    /// from a small volume kept here; every change is in <see cref="Changes"/>.
    /// </summary>
    private sealed class FilesHelper : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<string, (string Script, string[] Args, bool Stdin)> _execs = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _exits = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private int _next;

        public FilesHelper(PageRig page)
        {
            _listener.Start();
            _accepting = AcceptAsync();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            page.Services.AddSingleton(new DockerApi($"tcp://127.0.0.1:{port}", page.Rig.Engine));
            page.Services.AddSingleton(new DockerCli(page.Rig.Options)
            {
                Runner = (args, options, ct) => args switch
                {
                    ["container", "inspect", "--format", "{{.Image}}", _] => Task.FromResult(new ProcessResult(0, "sha256:gitberth-image\n", "")),
                    ["container", "inspect", "--format", "{{json .Mounts}}", _] => Task.FromResult(new ProcessResult(0, "[]\n", "")),
                    _ => page.Rig.Engine.RunAsync(args, options, ct),
                },
            });
            page.Rig.Engine.Images["sha256:gitberth-image"] = new JsonObject { ["Id"] = "sha256:gitberth-image", ["Config"] = new JsonObject { ["Volumes"] = new JsonObject { ["/data"] = new JsonObject() } } };
            page.Rig.Engine.Answers = Answer;
        }

        public List<string> Changes { get; } = [];

        /// <summary>The helpers made, and removed, by name.</summary>
        public ConcurrentQueue<string> Made { get; } = new();

        public ConcurrentQueue<string> Removed { get; } = new();

        /// <summary>The next listing has more entries than the tab shows.</summary>
        public bool Many { get; set; }

        private readonly PageRigEngineMounts _mounts = new();

        /// <summary>A volume (and a read-only host folder) mounted in the container, as Docker's inspect lists them.</summary>
        public void Mount(string container, string volume = "gb-orb-data", string target = "/data") => _mounts.Add(container, volume, target);

        private HttpResponseMessage? Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method.Method;
            if (method == "GET" && _mounts.Inspect(path) is { } inspect) return Json(inspect.ToJsonString());
            if (method == "POST" && path.EndsWith("/containers/create", StringComparison.Ordinal))
            {
                Made.Enqueue(Uri.UnescapeDataString(request.RequestUri.Query.Split("name=")[1].Split('&')[0]));
                return Json("""{"Id":"files-helper","Warnings":[]}""", HttpStatusCode.Created);
            }
            if (method == "POST" && path.Contains("/containers/", StringComparison.Ordinal) && path.EndsWith("/start", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (method == "DELETE" && path.Contains("/containers/", StringComparison.Ordinal))
            {
                Removed.Enqueue(Uri.UnescapeDataString(path.Split('/')[^1]));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (method == "POST" && path.EndsWith("/exec", StringComparison.Ordinal))
            {
                var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
                var cmd = body["Cmd"]!.AsArray().Select(c => (string)c!).ToArray();
                var id = $"exec-{Interlocked.Increment(ref _next)}";
                _execs[id] = (cmd[2], cmd[4..], body["AttachStdin"]?.GetValue<bool>() == true);
                return Json($$"""{"Id":"{{id}}"}""", HttpStatusCode.Created);
            }
            if (method == "GET" && path.Contains("/exec/", StringComparison.Ordinal) && path.EndsWith("/json", StringComparison.Ordinal))
            {
                var id = path.Split('/')[^2];
                return Json($$"""{"Running":false,"ExitCode":{{_exits.GetValueOrDefault(id)}}}""");
            }
            return null;
        }

        // The volume's answers to the helper's scripts.
        private (int Exit, byte[] Out, string Err) Run(string script, string[] args, byte[] input)
        {
            static byte[] Records(params string[] records) => Encoding.UTF8.GetBytes(string.Concat(records.Select(r => r + "\0")));
            lock (Changes)
            {
                if (script == AppFiles.ListScript)
                {
                    if (Many) return (0, Records([.. Enumerable.Range(0, AppFiles.MaxEntries + 1).Select(i => $"f\t1\t1733300000.5\t644\t0\t0\t\tfile{i}.txt")]), "");
                    return args[0] switch
                    {
                        "" => (0, Records("f\t15\t1733300000.5\t644\t1000\t1000\t\tsettings.json", "d\t4096\t1733300000.5\t755\t0\t0\t\tlogs",
                            "l\t9\t1733300000.5\t777\t0\t0\t/etc/orb\tcurrent", "p\t0\t1733300000.5\t644\t0\t0\t\tfifo", "f\t2000000\t1733300000.5\t644\t0\t0\t\tbig.bin",
                            "f\t3\t\t644\t0\t0\t\tbinary.dat"), ""),
                        "logs" => (0, Records("f\t120\t1733300000.5\t644\t0\t0\t\tapp.log"), ""),
                        _ => (4, [], "missing"),
                    };
                }
                if (script == AppFiles.ReadScript)
                    return args[0] switch
                    {
                        "settings.json" => (0, Encoding.UTF8.GetBytes("{\"mode\":\"demo\"}"), ""),
                        "binary.dat" => (0, [0x47, 0x00, 0x42], ""),
                        _ => (4, [], "not a file"),
                    };
                var name = string.Join('/', args.Take(2));
                if (script == AppFiles.WriteScript)
                {
                    // As the script does: the input ends with the call's marker ($3), which comes off; else it was cut short.
                    var marker = Encoding.ASCII.GetBytes(args[2]);
                    if (!input.AsSpan().EndsWith(marker)) return (9, [], "cut short");
                    Changes.Add($"write {name} {Encoding.UTF8.GetString(input[..^marker.Length])}");
                }
                else if (script == AppFiles.FolderScript) Changes.Add($"folder {name}");
                else if (script == AppFiles.RenameScript) Changes.Add($"rename {name} {args[2]}");
                else if (script == AppFiles.DeleteScript) Changes.Add($"delete {name}");
                return (0, [], "");
            }
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        // POST /v1.xx/exec/{id}/start, hijacked: 101, then the input (until the client closes its side), then the frames.
        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1) head.Append((char)one[0]);
                var lines = head.ToString().Split("\r\n");
                var id = lines[0].Split(' ')[1].Split('/')[^2];
                var length = lines.Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Select(l => int.Parse(l[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
                await stream.ReadExactlyAsync(new byte[length]);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"));
                var (script, args, stdin) = _execs[id];
                var input = new MemoryStream();
                if (stdin) await stream.CopyToAsync(input);
                var (exit, output, error) = Run(script, args, input.ToArray());
                _exits[id] = exit;
                await FrameAsync(stream, 1, output);
                await FrameAsync(stream, 2, Encoding.UTF8.GetBytes(error));
                client.Client.Shutdown(SocketShutdown.Send);
                try
                {
                    await stream.CopyToAsync(Stream.Null);
                }
                catch (IOException)
                {
                }
            }
        }

        private static async Task FrameAsync(Stream stream, byte kind, byte[] payload)
        {
            if (payload.Length == 0) return;
            var header = new byte[8];
            header[0] = kind;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)payload.Length);
            await stream.WriteAsync(header);
            await stream.WriteAsync(payload);
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        /// <summary>Stops answering: the next exec can't be reached.</summary>
        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_stop.IsCancellationRequested) await StopAsync();
            _stop.Dispose();
        }
    }

    /// <summary>The containers' inspects with the mounts a test gave them (a volume, and a read-only host folder).</summary>
    private sealed class PageRigEngineMounts
    {
        private readonly ConcurrentDictionary<string, JsonObject> _inspects = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (string Volume, string Target)> _mounts = new(StringComparer.Ordinal);

        public void Add(string container, string volume, string target) => _mounts[container] = (volume, target);

        // GET /containers/{name}/json for a container with mounts: its fixture's inspect, with them.
        public JsonObject? Inspect(string path)
        {
            var match = System.Text.RegularExpressions.Regex.Match(path, "/containers/([^/]+)/json$");
            if (!match.Success || !_mounts.TryGetValue(match.Groups[1].Value, out var mount)) return null;
            return _inspects.GetOrAdd(match.Groups[1].Value, name =>
            {
                var inspect = (JsonObject)JsonNode.Parse(DockerFixtures.Inspect(name).ToJsonString())!;
                inspect["Mounts"] = new JsonArray(
                    new JsonObject { ["Type"] = "volume", ["Name"] = mount.Volume, ["Source"] = $"/var/lib/docker/volumes/{mount.Volume}/_data", ["Destination"] = mount.Target, ["RW"] = true },
                    new JsonObject { ["Type"] = "bind", ["Source"] = $"/srv/{name}/config", ["Destination"] = "/config", ["RW"] = false });
                return inspect;
            });
        }
    }
}
