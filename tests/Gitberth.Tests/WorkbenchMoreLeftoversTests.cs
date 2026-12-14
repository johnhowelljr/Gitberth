using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Workbench;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The Files tab and config files where b7's tests didn't go: a file that isn't UTF-8, a helper Docker won't start, an exec
/// it refuses, a helper it won't remove, a read-only mount, a download that fails after it started; a config file for no
/// app, one that can't be written to the data folder, and a Compose app's mounts by service.
/// </summary>
public sealed class WorkbenchMoreLeftoversTests
{
    private static readonly FileMount Data = new("data", "/var/lib/docker/volumes/data/_data", "/data", ReadOnly: false);

    // Docker's side of one exec's own connection: the request read, then the file's bytes as stdout.
    private static (int Port, Task Served) Exec(byte[] stdout)
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var served = Task.Run(async () =>
        {
            try
            {
                using var client = await server.AcceptSocketAsync();
                var buffer = new byte[64 * 1024];
                var read = 0;
                string head;
                while (!(head = Encoding.ASCII.GetString(buffer, 0, read)).Contains("\r\n\r\n", StringComparison.Ordinal))
                    read += await client.ReceiveAsync(buffer.AsMemory(read));
                var length = int.Parse(head[(head.IndexOf("Content-Length: ", StringComparison.Ordinal) + 16)..].Split('\r')[0], System.Globalization.CultureInfo.InvariantCulture);
                var body = read - (head.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4);
                while (body < length) body += await client.ReceiveAsync(buffer.AsMemory(0, Math.Min(buffer.Length, length - body)));
                await client.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 UPGRADED\r\n\r\n"), SocketFlags.None);
                await client.SendAsync(new byte[] { 1, 0, 0, 0, 0, 0, 0, (byte)stdout.Length }.Concat(stdout).ToArray(), SocketFlags.None);
                client.Shutdown(SocketShutdown.Send);
                try { while (await client.ReceiveAsync(new byte[1024], SocketFlags.None) > 0) { } }
                catch (SocketException) { }
            }
            finally
            {
                server.Stop();
            }
        });
        return (((IPEndPoint)server.LocalEndpoint).Port, served);
    }

    // Gitberth in its own container (its image read by the docker CLI), and Docker's API as `refuse` lets it answer.
    private static AppFiles Files(int port, Func<string, bool>? refuse = null)
    {
        var options = new GitberthOptions { DataDir = Path.GetTempPath(), RunningInContainer = true, OwnContainer = "gitberth" };
        var cli = new DockerCli(options) { Runner = (_, _, _) => Task.FromResult(new ProcessResult(0, "sha256:own\n", "")) };
        var api = new DockerApi($"tcp://127.0.0.1:{port}", new EngineAnswers((request, path, _) => Task.FromResult(
            refuse?.Invoke($"{request.Method} {path}") == true ? EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is busy")
            : path == "/containers/json" ? EngineAnswers.Json("[]")
            : path.StartsWith("/images/", StringComparison.Ordinal) ? EngineAnswers.Json("""{"Config":{}}""")
            : path == "/containers/create" ? EngineAnswers.Json("""{"Id":"helper"}""")
            : path.EndsWith("/exec", StringComparison.Ordinal) ? EngineAnswers.Json("""{"Id":"e1"}""")
            : path == "/exec/e1/json" ? EngineAnswers.Json("""{"Running":false,"ExitCode":0}""")
            : EngineAnswers.NoContent())));
        return new AppFiles(TestEngines.Of(api: api), new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance), options, NullLogger<AppFiles>.Instance);
    }

    [Fact]
    public async Task A_file_that_isnt_utf8_or_a_helper_docker_wont_start_run_or_remove_says_why()
    {
        // Bytes that aren't UTF-8 (and no NUL): the editor won't take it. Docker won't remove the helper after: let go of.
        var (port, served) = Exec([0xC3, 0x28, 0x41]);
        await using (var files = Files(port, refuse: call => call.StartsWith("DELETE", StringComparison.Ordinal)))
        {
            Assert.Equal((null, "It isn't UTF-8 text: download it instead."), await files.ReadTextAsync("gb-web", Data, "notes.txt"));
        }
        await served.WaitAsync(TimeSpan.FromSeconds(30));

        // Docker won't start the helper: it's removed again, and the tab says why.
        await using (var files = Files(1, refuse: call => call.EndsWith("/start", StringComparison.Ordinal)))
            Assert.StartsWith("Gitberth couldn't open /data:", (await files.ReadTextAsync("gb-web", Data, "notes.txt")).Problem);
        // Docker refuses the helper's exec.
        await using (var files = Files(1, refuse: call => call.EndsWith("/exec", StringComparison.Ordinal)))
            Assert.StartsWith("Docker couldn't read or change /data:", (await files.ReadTextAsync("gb-web", Data, "notes.txt")).Problem);
        // A read-only mount is never changed here.
        await using (var files = Files(1))
            Assert.Equal("/data is mounted read-only in the app, so Gitberth doesn't change it here.",
                (await files.DeleteAsync(new FilesOf("web", 1, "gb-web", Data with { ReadOnly = true }), "", "notes.txt")).Message);
    }

    // A response the download has started writing.
    private sealed class Started : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    [Fact]
    public async Task A_download_that_fails_after_it_started_is_cut_off()
    {
        var tickets = new WorkbenchTickets();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(tickets);
        builder.Services.AddSingleton(Files(1, refuse: _ => true));
        await using var app = builder.Build();
        FileEndpoints.Map(app);
        var download = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == FileEndpoints.DownloadPath).RequestDelegate!;
        var ticket = tickets.Issue(TicketKind.Download, "admin", "gb-web", "gb-web", new FileTicket(new FilesOf("web", 1, "gb-web", Data), "notes.txt", Folder: false));
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"));
        context.Request.QueryString = new QueryString("?ticket=" + Uri.EscapeDataString(ticket));
        context.Features.Set<IHttpResponseFeature>(new Started());

        await download(context);

        // Nothing more is written once the answer has started: it's cut off rather than turned into a 404.
        Assert.Equal(200, context.Response.StatusCode);
    }

    [Fact]
    public async Task Config_files_for_no_app_or_that_cant_be_written_say_why_and_a_compose_apps_mounts_go_by_service()
    {
        using var rig = new AppsRig();
        var self = new SelfContainer(rig.Cli, rig.Options, NullLogger<SelfContainer>.Instance) { DataHostDir = "/var/lib/docker/volumes/gitberth-data/_data" };
        var configs = new ConfigFiles(rig.Db, rig.Protector, self, rig.Options, NullLogger<ConfigFiles>.Instance, new Lazy<AppCatalog>(() => rig.Catalog));
        var input = new ConfigFileInput("/etc/app.yml", "a: 1\n", Secret: false, "0644", null);

        var none = await configs.SaveAsync("nothing-here", null, input);
        Assert.Equal((false, "There's no container called nothing-here."), (none.Ok, none.Message));

        // The app's folder in the data folder is a file: the file is saved but can't be written there.
        Directory.CreateDirectory(Path.Combine(rig.Options.DataDir, "configs"));
        await File.WriteAllTextAsync(ConfigFiles.FolderOf(rig.Options, rig.OrbId), "not a folder");
        var unwritten = await configs.SaveAsync("gb-orb", null, input);
        Assert.False(unwritten.Ok);
        Assert.StartsWith("It's saved, but Gitberth couldn't write it to its data folder:", unwritten.Message);

        // A Compose app's mounts, by service: a file of its web service's (orb has none: left out) and its worker's.
        File.Delete(ConfigFiles.FolderOf(rig.Options, rig.OrbId));
        await rig.AddAsync(new ConfigFile { AppId = rig.OrbId, Path = "/etc/worker.yml", Service = "worker", ContentProtected = rig.Protector.Protect("b: 2\n"), Mode = 420 });
        var mounts = await configs.ComposeMountsAsync((await rig.RowAsync(a => a.Id == rig.OrbId))!);
        Assert.Equal(["worker"], mounts.Keys);
    }
}
