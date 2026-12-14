using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Gitberth.Docker;
using Gitberth.Workbench;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The Files tab's downloads and uploads refused before anything is read (signed out, a ticket that's gone, an upload that
/// isn't a form, a download Docker can't start), the words for each helper's exit and a size, and the streams that count
/// what goes by.
/// </summary>
public sealed class WorkbenchLeftoversTests
{
    private static readonly FileMount Data = new("data", "/var/lib/docker/volumes/data/_data", "/data", ReadOnly: false);
    private static readonly FilesOf Of = new("web", 1, "gb-web", Data);

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/version"
                ? EngineAnswers.Json("""{"ApiVersion":"1.47","Version":"28.0.0"}""")
                : EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is busy"));
    }

    [Fact]
    public async Task A_download_or_upload_without_a_sign_in_a_ticket_a_form_or_docker_is_refused_in_words()
    {
        var options = new GitberthOptions { DataDir = Path.GetTempPath() };
        var tickets = new WorkbenchTickets();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(tickets);
        builder.Services.AddSingleton(new AppFiles(TestEngines.Of(api: new DockerApi("tcp://127.0.0.1:2375", new Refusing())), new SelfContainer(new DockerCli(options), options, NullLogger<SelfContainer>.Instance), options, NullLogger<AppFiles>.Instance));
        await using var app = builder.Build();
        FileEndpoints.Map(app);
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        RequestDelegate Of(string path) => endpoints.Single(e => e.RoutePattern.RawText == path).RequestDelegate!;

        async Task<(int Status, string Body)> CallAsync(string path, string? user, string query = "", string? contentType = null)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services };
            if (user is not null) context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], "test"));
            context.Request.QueryString = new QueryString(query);
            context.Request.ContentType = contentType;
            var body = new MemoryStream();
            context.Response.Body = body;
            await Of(path)(context);
            return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
        }

        Assert.Equal((401, "You're signed out. Sign in again, then try once more."), await CallAsync(FileEndpoints.DownloadPath, null));
        Assert.Equal(403, (await CallAsync(FileEndpoints.UploadPath, "admin", "?ticket=gone")).Status);
        var upload = tickets.Issue(TicketKind.Upload, "admin", "gb-web", "gb-web", new FileTicket(WorkbenchLeftoversTests.Of, "", Folder: true));
        Assert.Equal((400, "The files have to come as a form upload."), await CallAsync(FileEndpoints.UploadPath, "admin", "?ticket=" + Uri.EscapeDataString(upload), "text/plain"));
        var download = tickets.Issue(TicketKind.Download, "admin", "gb-web", "gb-web", new FileTicket(WorkbenchLeftoversTests.Of, "notes.txt", Folder: false));
        var failed = await CallAsync(FileEndpoints.DownloadPath, "admin", "?ticket=" + Uri.EscapeDataString(download));
        Assert.Equal(404, failed.Status);
        Assert.Contains("/data", failed.Body);
    }

    [Fact]
    public void Each_helpers_exit_and_a_size_have_their_words()
    {
        Assert.Equal("data", Data.Title);
        Assert.Equal("/srv/media", (Data with { Volume = null, Source = "/srv/media" }).Title);
        Assert.Equal("It's larger than 1 MiB, the most the editor takes.", AppFiles.Sentence(6, "", "big.bin", Data));
        Assert.Equal("Docker said no.", AppFiles.Sentence(-1, "Docker said no.", "", Data));
        Assert.Equal("1.5 GiB", AppFiles.Size(3L << 29));
    }

    [Fact]
    public async Task The_streams_that_count_what_goes_by_count_both_ways()
    {
        var write = typeof(AppFiles).GetNestedType("CountingStream", BindingFlags.NonPublic)!;
        var inner = new MemoryStream();
        var counting = (Stream)Activator.CreateInstance(write, inner)!;
        Assert.Equal((false, false, true), (counting.CanRead, counting.CanSeek, counting.CanWrite));
        Assert.Throws<NotSupportedException>(() => counting.Length);
        Assert.Equal(0, counting.Position);
        Assert.Throws<NotSupportedException>(() => counting.Position = 1);
        Assert.Throws<NotSupportedException>(() => counting.Read(new byte[1], 0, 1));
        Assert.Throws<NotSupportedException>(() => counting.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => counting.SetLength(1));
        counting.Write([1, 2, 3], 0, 3);
        await counting.WriteAsync(new byte[] { 4 }, 0, 1, CancellationToken.None);
        counting.Flush();
        await counting.FlushAsync(CancellationToken.None);
        Assert.Equal(4L, write.GetProperty("Count")!.GetValue(counting));

        var read = typeof(AppFiles).GetNestedType("CountingReadStream", BindingFlags.NonPublic)!;
        var reading = (Stream)Activator.CreateInstance(read, new MemoryStream([1, 2, 3, 4, 5]))!;
        Assert.Equal((true, false, false), (reading.CanRead, reading.CanSeek, reading.CanWrite));
        Assert.Throws<NotSupportedException>(() => reading.Length);
        Assert.Equal(0, reading.Position);
        Assert.Throws<NotSupportedException>(() => reading.Position = 1);
        Assert.Throws<NotSupportedException>(() => reading.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => reading.SetLength(1));
        Assert.Throws<NotSupportedException>(() => reading.Write([1], 0, 1));
        reading.Flush();
        Assert.Equal(2, reading.Read(new byte[2], 0, 2));
        Assert.Equal(3, await reading.ReadAsync(new byte[8], 0, 8, CancellationToken.None));
        Assert.Equal(5L, read.GetProperty("Count")!.GetValue(reading));
    }
}
