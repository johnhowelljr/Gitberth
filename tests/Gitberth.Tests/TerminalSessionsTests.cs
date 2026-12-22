using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Gitberth.Docker;
using Gitberth.Workbench;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// An app's terminal from its page's socket to the shell's exec and back: the shell ending (its exit code said, or not when
/// Docker can't say), nobody typing until it closes, the page closing first while Docker hangs up, a resize Docker refuses,
/// and the refusals before anything opens (Docker can't run the probe, no shell in the image, the terminal's exec refused, a
/// page that went away meanwhile). The page is a socket of the test's own; Docker's execs are a loopback server.
/// </summary>
public sealed class TerminalSessionsTests
{
    /// <summary>The page's end of the socket: what it types and says, what it was sent, and its close.</summary>
    private sealed class Page : WebSocket
    {
        private readonly Channel<(WebSocketMessageType Type, byte[] Bytes)> _incoming = Channel.CreateUnbounded<(WebSocketMessageType, byte[])>();
        private WebSocketState _state = WebSocketState.Open;
        private readonly List<(WebSocketMessageType Type, string Text)> _sent = [];

        public bool SendFails { get; init; }
        public bool CloseFails { get; init; }
        public TaskCompletionSource ClosedByGitberth { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Output { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(WebSocketMessageType Type, string Text)> Sent
        {
            get { lock (_sent) return [.. _sent]; }
        }

        public void Type(string text) => _incoming.Writer.TryWrite((WebSocketMessageType.Binary, Encoding.UTF8.GetBytes(text)));
        public void Say(string json) => _incoming.Writer.TryWrite((WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json)));
        public void Close() => _incoming.Writer.TryWrite((WebSocketMessageType.Close, []));

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() { }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
        {
            if (CloseFails) throw new WebSocketException("The page went away.");
            _state = _state == WebSocketState.CloseReceived ? WebSocketState.Closed : WebSocketState.CloseSent;
            ClosedByGitberth.TrySetResult();
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var (type, bytes) = await _incoming.Reader.ReadAsync(ct);
            if (type == WebSocketMessageType.Close)
            {
                _state = _state == WebSocketState.CloseSent ? WebSocketState.Closed : WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "closed");
            }
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes.Length, type, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken ct)
        {
            if (SendFails) throw new WebSocketException("The page went away.");
            lock (_sent) _sent.Add((messageType, Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count)));
            if (messageType == WebSocketMessageType.Binary) Output.TrySetResult();
            return Task.CompletedTask;
        }
    }

    // Docker's side of the execs' own connections, one after another: each request read, then what its step does.
    private static (int Port, Task Served) Execs(params Func<Socket, Task>[] steps)
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var served = Task.Run(async () =>
        {
            try
            {
                foreach (var step in steps)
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
                    await step(client);
                }
            }
            finally
            {
                server.Stop();
            }
        });
        return (((IPEndPoint)server.LocalEndpoint).Port, served);
    }

    private static Task Send(Socket socket, string text) => socket.SendAsync(Encoding.ASCII.GetBytes(text), SocketFlags.None);

    // The shell probe's exec: bash is there.
    private static async Task Bash(Socket socket)
    {
        await Send(socket, "HTTP/1.1 101 UPGRADED\r\n\r\n");
        var path = Encoding.ASCII.GetBytes("/bin/bash\n");
        await socket.SendAsync(new byte[] { 1, 0, 0, 0, 0, 0, 0, (byte)path.Length }.Concat(path).ToArray(), SocketFlags.None);
        socket.Shutdown(SocketShutdown.Send);
        await Drain(socket);
    }

    // Whatever comes until the other side is done.
    private static async Task Drain(Socket socket)
    {
        try { while (await socket.ReceiveAsync(new byte[4096], SocketFlags.None) > 0) { } }
        catch (SocketException) { }
    }

    private static readonly WorkbenchTicket Ticket = new(TicketKind.Terminal, "admin", "gb-web", "gb-web", new TerminalDetails("web", null, null, Root: true, 80, 24),
        DateTime.UtcNow.AddMinutes(1));

    // Docker's API: the execs made (the probe, then the terminal's), their states, and a resize it refuses.
    private static DockerApi Api(int port, int probeExit = 0, bool refuseProbe = false, bool refuseTerminal = false, bool stateUnreadable = false) =>
        new($"tcp://127.0.0.1:{port}", new EngineAnswers(async (request, path, ct) =>
        {
            if (path.EndsWith("/exec", StringComparison.Ordinal))
            {
                var tty = (await request.Content!.ReadAsStringAsync(ct)).Contains("\"Tty\":true", StringComparison.Ordinal);
                if (tty ? refuseTerminal : refuseProbe) return EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is busy");
                return EngineAnswers.Json(tty ? """{"Id":"term"}""" : """{"Id":"probe"}""");
            }
            if (path == "/exec/probe/json") return EngineAnswers.Json($$"""{"Running":false,"ExitCode":{{probeExit}}}""");
            if (path == "/exec/term/json")
                return stateUnreadable ? throw new HttpRequestException("Docker isn't answering.") : EngineAnswers.Json("""{"Running":false,"ExitCode":0}""");
            return EngineAnswers.Error(HttpStatusCode.InternalServerError, "can't resize now");
        }));

    private static TerminalSessions Sessions(AppsRig rig, DockerApi api, TimeSpan? idle = null) =>
        new(TestEngines.Of(api: api), rig.Catalog, new WorkbenchTickets(), rig.Activity, NullLogger<TerminalSessions>.Instance) { IdleAfter = idle ?? TerminalSessions.Idle };

    [Theory]
    [InlineData(false, """{"type":"exit","code":0}""")]
    [InlineData(true, """{"type":"exit","code":null}""")]
    public async Task A_shell_that_ends_says_so_to_the_page_even_when_docker_cant_say_its_exit_code(bool unreadable, string said)
    {
        using var rig = new AppsRig();
        // Activity can't be written: the terminal works all the same.
        await using (var db = rig.Db.CreateDbContext())
        {
            var table = db.Model.FindEntityType(typeof(Data.ActivityEntry))!.GetTableName();
            await db.Database.ExecuteSqlRawAsync($"CREATE TRIGGER refuse_activity BEFORE INSERT ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;");
        }
        var typed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (port, served) = Execs(Bash, async socket =>
        {
            await Send(socket, "HTTP/1.1 101 UPGRADED\r\n\r\nhello");
            // The shell ends once something was typed.
            await socket.ReceiveAsync(new byte[4096], SocketFlags.None);
            socket.Shutdown(SocketShutdown.Send);
            await Drain(socket);
        });
        var page = new Page();
        var run = Sessions(rig, Api(port, stateUnreadable: unreadable)).RunAsync(page, Ticket, "10.1.1.50", CancellationToken.None);

        await page.Output.Task.WaitAsync(TimeSpan.FromSeconds(30));
        page.Say("""{"type":"resize","cols":100,"rows":30}""");
        page.Type("exit\r");
        await page.ClosedByGitberth.Task.WaitAsync(TimeSpan.FromSeconds(30));
        page.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        await served.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains((WebSocketMessageType.Binary, "hello"), page.Sent);
        Assert.Contains((WebSocketMessageType.Text, said), page.Sent);
    }

    [Fact]
    public async Task A_terminal_nobody_types_into_closes_and_the_shell_is_hung_up()
    {
        using var rig = new AppsRig();
        var (port, served) = Execs(Bash, async socket =>
        {
            await Send(socket, "HTTP/1.1 101 UPGRADED\r\n\r\n");
            await Drain(socket);
        });
        var page = new Page();
        var run = Sessions(rig, Api(port), idle: TimeSpan.FromMilliseconds(300)).RunAsync(page, Ticket, null, CancellationToken.None);

        await page.ClosedByGitberth.Task.WaitAsync(TimeSpan.FromSeconds(30));
        page.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        await served.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains((WebSocketMessageType.Text, """{"type":"error","message":"Closed after 0 seconds without input. Open it again to go on."}"""), page.Sent);
    }

    [Fact]
    public async Task A_page_that_closes_first_hangs_the_shell_up_even_when_docker_has_hung_up_already()
    {
        using var rig = new AppsRig();
        var (port, served) = Execs(Bash, async socket =>
        {
            await Send(socket, "HTTP/1.1 101 UPGRADED\r\n\r\n");
            // Ctrl-C comes: Docker drops the connection at once.
            await socket.ReceiveAsync(new byte[4096], SocketFlags.None);
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        });
        var page = new Page();
        var run = Sessions(rig, Api(port)).RunAsync(page, Ticket, null, CancellationToken.None);
        page.Close();

        await run.WaitAsync(TimeSpan.FromSeconds(30));
        await served.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.DoesNotContain(page.Sent, m => m.Type == WebSocketMessageType.Text);
    }

    [Fact]
    public async Task A_terminal_that_cant_open_says_why_before_closing()
    {
        using var rig = new AppsRig();
        async Task<Page> RefusedAsync(DockerApi api, Page? page = null)
        {
            page ??= new Page();
            await Sessions(rig, api).RunAsync(page, Ticket, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            return page;
        }
        string Said(Page page) => (string)System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(page.Sent, m => m.Type == WebSocketMessageType.Text).Text)!["message"]!;

        // Docker can't run the probe.
        Assert.Contains("Docker couldn't open a shell in gb-web", Said(await RefusedAsync(Api(1, refuseProbe: true))));
        // No shell in the image.
        var (port, served) = Execs(async socket => { await Send(socket, "HTTP/1.1 101 UPGRADED\r\n\r\n"); socket.Shutdown(SocketShutdown.Send); await Drain(socket); });
        Assert.Contains("There's no shell in gb-web's image", Said(await RefusedAsync(Api(port, probeExit: 127))));
        await served.WaitAsync(TimeSpan.FromSeconds(30));
        // The probe works, the terminal's exec is refused.
        (port, served) = Execs(Bash);
        Assert.Contains("Docker couldn't open a shell in gb-web", Said(await RefusedAsync(Api(port, refuseTerminal: true))));
        await served.WaitAsync(TimeSpan.FromSeconds(30));
        // The page went away meanwhile: nothing more can be said or closed, and nothing fails for it.
        var gone = await RefusedAsync(Api(1, refuseProbe: true), new Page { SendFails = true, CloseFails = true });
        Assert.Empty(gone.Sent);
    }

    [Fact]
    public async Task The_terminals_address_is_only_a_websocket()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(new WorkbenchTickets());
        using var rig = new AppsRig();
        builder.Services.AddSingleton(Sessions(rig, new DockerApi("tcp://127.0.0.1:2375", new EngineAnswers((_, _, _) => Task.FromResult(EngineAnswers.Json("{}"))))));
        await using var app = builder.Build();
        TerminalEndpoint.Map(app);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == TerminalEndpoint.Path);
        var context = new DefaultHttpContext { RequestServices = app.Services };
        var body = new MemoryStream();
        context.Response.Body = body;

        await endpoint.RequestDelegate!(context);

        Assert.Equal((400, "This is the terminal's WebSocket: open the terminal on an app's page."), (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray())));
    }

    // The security review of 2026-12-21: rights were asked once, when the socket opened, so a terminal outlived its person's
    // removal, a role without the terminal, or a new password meant to throw someone out, as long as they typed now and then.
    [Fact]
    public async Task A_terminal_closes_when_its_person_is_removed_loses_the_terminal_or_their_password_changes()
    {
        using var rig = new AppsRig();
        var users = new Security.UserAccounts(rig.Db);
        await users.EnsureOwnerAsync(Security.AdminPassword.Hash("first-password-1234"));
        var owner = users.FirstOwner!;
        var by = new Security.Who(owner.Id, owner.UserName, owner.Role);
        var invite = await users.InviteAsync(Data.UserRole.Developer, null, by);
        var (dana, error) = await users.UseLinkAsync(invite.Path![Security.UserAccounts.LinkPath.Length..], "dana", null, null, "their-password-123", null);
        Assert.Null(error);

        // A terminal of dana's, open and waiting for her to type; then the change; then what the page was told.
        async Task<string> ClosedByAsync(Func<Task> change)
        {
            var (port, served) = Execs(Bash, async socket =>
            {
                await Send(socket, "HTTP/1.1 101 UPGRADED\r\n\r\n$ ");
                await Drain(socket);
            });
            var sessions = new TerminalSessions(TestEngines.Of(api: Api(port)), rig.Catalog, new WorkbenchTickets(), rig.Activity, NullLogger<TerminalSessions>.Instance,
                users: users);
            var page = new Page();
            var now = users.Find(dana!.Id)!;
            var run = sessions.RunAsync(page, Ticket with { User = "dana" }, null, CancellationToken.None, new TerminalOwner(now.Id, now.Stamp));
            await page.Output.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await change();
            await page.ClosedByGitberth.Task.WaitAsync(TimeSpan.FromSeconds(10));
            page.Close();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            await served.WaitAsync(TimeSpan.FromSeconds(30));
            return (string)System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(page.Sent, m => m.Type == WebSocketMessageType.Text).Text)!["message"]!;
        }

        Assert.Contains("password changed", await ClosedByAsync(async () => Assert.Null((await users.ChangePasswordAsync(dana!.Id, "their-password-123", "another-password-1")).Error)));
        Assert.Contains("Viewers can't open an app's terminal", await ClosedByAsync(async () => Assert.Null(await users.ChangeRoleAsync(dana!.Id, Data.UserRole.Viewer, by))));
        Assert.Null(await users.ChangeRoleAsync(dana!.Id, Data.UserRole.Developer, by));
        Assert.Contains("isn't one of Gitberth's users any more", await ClosedByAsync(async () => Assert.Null(await users.RemoveAsync(dana!.Id, by))));
    }
}
