using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Gitberth.Agents;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Sources;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Gitberth.Tests;

/// <summary>
/// The upload endpoints' refusals, each one plain sentence, on an in-memory server: a person signed out, a body that isn't
/// a form, the page's token missing or wrong, an app that isn't there or isn't uploaded, nothing to save or restore, a
/// restore or a delete in the way, a disk that won't take it. A save that fails before its download starts says why; one
/// that fails part way cuts the download off. A token's upload refused for an ambiguous name, a name that can't be one, or
/// an app that isn't uploaded.
/// </summary>
public sealed class UploadEndpointsLeftoversTests : IAsyncLifetime
{
    private const string User = "X-Test-User";

    private readonly AppsRig _rig = new();
    private readonly BackupHost _host = new();
    private readonly AuditLog _audit = new();
    private ApiTokens _tokens = default!;
    private UploadStore _store = default!;
    private BackupService _backup = default!;
    private WebApplication _app = default!;
    private HttpClient _client = default!;
    private int _site;

    /// <summary>Signs in whoever the request's X-Test-User header names, as the cookie would.</summary>
    private sealed class TestSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Request.Headers.TryGetValue(User, out var name)
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name.ToString())], "Test")), "Test"))
                : AuthenticateResult.NoResult());
    }

    public async Task InitializeAsync()
    {
        _site = await _rig.AddAsync(new AppDefinition { Name = "site", Slug = "site", Source = AppSource.Upload, UploadName = "site.zip", UploadSha = new string('a', 64) });
        _tokens = new ApiTokens(_rig.Db, _rig.Settings, _audit);
        _store = new UploadStore(_rig.Options, NullLogger<UploadStore>.Instance);
        _backup = _host.Backup();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_rig.Db);
        builder.Services.AddSingleton(_rig.Settings);
        builder.Services.AddSingleton(_rig.Options);
        builder.Services.AddSingleton(_rig.Catalog);
        builder.Services.AddSingleton(_rig.Apps);
        builder.Services.AddSingleton(_rig.Book);
        builder.Services.AddSingleton(_audit);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddAntiforgery();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestSignIn>("Test", null);
        Gitberth.Security.Rights.AddGitberthRights(builder.Services);
        builder.Services.AddGitberthAgents();
        builder.Services.AddSingleton(_tokens);
        builder.Services.AddSingleton(_store);
        builder.Services.AddSingleton(new UploadApps(_store, _rig.Db, _rig.Apps, _rig.Actions, _rig.Catalog, new ProjectAnalyzer(), NullLogger<UploadApps>.Instance, audit: _audit));
        builder.Services.AddSingleton(_backup);
        builder.Services.AddSingleton(_host.Restore());
        _app = builder.Build();
        _app.Use(AgentPaths.Middleware);
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.Use(AgentPaths.ActorMiddleware);
        _app.MapGet("/test/token", (HttpContext context, IAntiforgery antiforgery) => antiforgery.GetAndStoreTokens(context).RequestToken!);
        UploadEndpoints.Map(_app);
        BackupEndpoints.Map(_app);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _audit.Dispose();
        _rig.Dispose();
        _host.Dispose();
    }

    private static byte[] Zip(params (string Path, string Text)[] entries)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in entries)
            {
                using var w = new StreamWriter(zip.CreateEntry(path).Open());
                w.Write(text);
            }
        return memory.ToArray();
    }

    // The page's token for the signed-in person, and its cookie, as the page has them.
    private async Task<(string Token, string Cookie)> TokenAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/test/token");
        request.Headers.Add(User, "admin");
        using var response = await _client.SendAsync(request);
        var cookie = response.Headers.GetValues("Set-Cookie").First().Split(';')[0];
        return (await response.Content.ReadAsStringAsync(), cookie);
    }

    // A form the page sends: its parts in order, each a field (name, text) or a file (name, file name, bytes).
    private async Task<HttpResponseMessage> PostAsync(string path, bool signedIn, string? cookie, params (string Name, string? FileName, byte[] Content)[] parts)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, fileName, content) in parts)
            if (fileName is null) form.Add(new ByteArrayContent(content), name);
            else form.Add(new ByteArrayContent(content), name, fileName);
        return await SendAsync(path, signedIn, cookie, form);
    }

    private async Task<HttpResponseMessage> SendAsync(string path, bool signedIn, string? cookie, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        if (signedIn) request.Headers.Add(User, "admin");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await _client.SendAsync(request);
    }

    private static (string, string?, byte[]) Field(string name, string value) => (name, null, System.Text.Encoding.UTF8.GetBytes(value));

    private static async Task Says(HttpResponseMessage response, HttpStatusCode status, string sentence)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(sentence, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_pages_upload_is_refused_until_its_signed_in_a_form_and_carries_the_pages_token_first()
    {
        var (token, cookie) = await TokenAsync();
        var zip = Zip(("index.html", "<p>hi</p>"));

        await Says(await PostAsync(UploadEndpoints.BrowserPath, false, cookie, Field("__RequestVerificationToken", token)), HttpStatusCode.Unauthorized,
            "You're signed out. Sign in again, then upload it.");
        await Says(await SendAsync(UploadEndpoints.BrowserPath, true, cookie, new StringContent("site")), HttpStatusCode.BadRequest,
            "The upload has to come as a form upload.");
        await Says(await PostAsync(UploadEndpoints.BrowserPath, true, cookie, Field("kind", "archive")), HttpStatusCode.BadRequest,
            "The page's form token didn't come first. Reload the page and try again.");
        await Says(await PostAsync(UploadEndpoints.BrowserPath, true, cookie, Field("__RequestVerificationToken", "not the token")), HttpStatusCode.BadRequest,
            "The page's form token wasn't accepted. Reload the page and try again.");
        await Says(await PostAsync(UploadEndpoints.BrowserPath + "?app=nope", true, cookie, Field("__RequestVerificationToken", token)), HttpStatusCode.NotFound,
            "There's no app called nope.");
        await Says(await PostAsync(UploadEndpoints.BrowserPath + "?app=gb-orb", true, cookie, Field("__RequestVerificationToken", token)), HttpStatusCode.NotFound,
            "orb isn't an uploaded app, so it takes no upload.");
        await Says(await PostAsync(UploadEndpoints.BrowserPath, true, cookie, Field("__RequestVerificationToken", token), Field("what", "archive")), HttpStatusCode.BadRequest,
            "The upload didn't say whether it's an archive or a folder. Reload the page and try again.");
        await Says(await PostAsync(UploadEndpoints.BrowserPath, true, cookie, Field("__RequestVerificationToken", token), Field("kind", "archive"), Field("notes", "x")),
            HttpStatusCode.BadRequest, "No file came with the upload.");

        // An uploaded app's new version: deployed at once.
        var taken = await PostAsync(UploadEndpoints.BrowserPath + "?app=gb-site", true, cookie, Field("__RequestVerificationToken", token), Field("kind", "archive"), ("file", "site.zip", zip));
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var body = JsonNode.Parse(await taken.Content.ReadAsStringAsync())!;
        Assert.Equal(("gb-site", "site.zip"), (body["app"]!.GetValue<string>(), body["name"]!.GetValue<string>()));
        Assert.True(body["deployment_id"]!.GetValue<int>() > 0);
    }

    // An app being deleted: no deploy starts for it.
    private void Deleting(int appId)
    {
        var deleting = (System.Collections.Concurrent.ConcurrentDictionary<int, byte>)typeof(Services.AppActions)
            .GetField("_deleting", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(_rig.Actions)!;
        deleting[appId] = 0;
    }

    // Uploads can't be staged: where they're staged is a file.
    private void StagingIsAFile()
    {
        if (Directory.Exists(_store.StagingRoot)) Directory.Delete(_store.StagingRoot, recursive: true);
        Directory.CreateDirectory(Path.GetDirectoryName(_store.StagingRoot)!);
        File.WriteAllText(_store.StagingRoot, "not a folder");
    }

    [Fact]
    public async Task The_pages_upload_says_when_the_app_is_being_deleted_or_the_disk_wont_take_it()
    {
        var (token, cookie) = await TokenAsync();
        var zip = Zip(("index.html", "<p>hi</p>"));
        Deleting(_site);

        await Says(await PostAsync(UploadEndpoints.BrowserPath + "?app=gb-site", true, cookie, Field("__RequestVerificationToken", token), Field("kind", "archive"), ("file", "site.zip", zip)),
            HttpStatusCode.Conflict, "The app is being deleted, so it isn't deployed.");

        StagingIsAFile();
        var full = await PostAsync(UploadEndpoints.BrowserPath, true, cookie, Field("__RequestVerificationToken", token), Field("kind", "archive"), ("file", "site.zip", zip));
        Assert.Equal(HttpStatusCode.InsufficientStorage, full.StatusCode);
        Assert.StartsWith("The upload couldn't be written here: ", await full.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_restores_upload_is_refused_until_its_signed_in_a_form_with_the_token_first_and_a_file_and_while_a_restore_runs()
    {
        var (token, cookie) = await TokenAsync();
        var file = new byte[] { 1, 2, 3 };

        await Says(await PostAsync("/backup/upload", false, cookie, ("file", "x.gbak", file)), HttpStatusCode.Unauthorized,
            "You're signed out. Sign in again, then upload the file.");
        await Says(await SendAsync("/backup/upload", true, cookie, new StringContent("x")), HttpStatusCode.BadRequest, "The file has to come as a form upload.");
        await Says(await PostAsync("/backup/upload", true, cookie, ("file", "x.gbak", file)), HttpStatusCode.BadRequest,
            "The page's form token didn't come first. Reload the page and try again.");
        await Says(await PostAsync("/backup/upload", true, cookie, Field("__RequestVerificationToken", "nope")), HttpStatusCode.BadRequest,
            "The page's form token wasn't accepted. Reload the page and try again.");
        await Says(await PostAsync("/backup/upload", true, cookie, Field("__RequestVerificationToken", token), Field("notes", "x")), HttpStatusCode.BadRequest,
            "No file came with the upload.");

        // Where the upload goes is a file: the disk "won't take it".
        Directory.CreateDirectory(Path.GetDirectoryName(_host.Paths.RestoreDir)!);
        await File.WriteAllTextAsync(_host.Paths.RestoreDir, "not a folder");
        var full = await PostAsync("/backup/upload", true, cookie, Field("__RequestVerificationToken", token), ("file", "x.gbak", file));
        Assert.Equal(HttpStatusCode.InsufficientStorage, full.StatusCode);
        Assert.StartsWith("The file couldn't be written here: ", await full.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_restores_upload_is_refused_while_a_restore_runs()
    {
        var (token, cookie) = await TokenAsync();
        var restore = _app.Services.GetRequiredService<RestoreService>();
        // Phase one running: a restore that can't end until the test lets it.
        var held = new TaskCompletionSource();
        typeof(RestoreService).GetField("_phaseOne", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(restore, held.Task);
        try
        {
            await Says(await PostAsync("/backup/upload", true, cookie, Field("__RequestVerificationToken", token), ("file", "x.gbak", [1, 2, 3])), HttpStatusCode.Conflict,
                "A restore is running.");
        }
        finally
        {
            held.SetResult();
        }
    }

    [Fact]
    public async Task A_save_that_cant_start_says_why_and_one_that_fails_part_way_cuts_its_download_off()
    {
        // Another save is being written: it holds the download of this one.
        using var key = BackupKey.ForNewFile(BackupHost.Passphrase, 1000, 4096);
        var first = await _backup.StartSaveAsync(new BackupChoice(new HashSet<string> { "gitberth" }, false), BackupHost.Passphrase);
        var second = await _backup.StartSaveAsync(new BackupChoice(new HashSet<string> { "gitberth" }, false), BackupHost.Passphrase);
        var hold = new HeldStream();
        var writing = _backup.WriteAsync(_backup.Claim(first.Id)!, hold, default);
        await hold.Started.Task.WaitAsync(Eventually.Limit);
        await Says(await GetAsync($"/backup/download/{second.Id}"), HttpStatusCode.Conflict, "Another save is being made. Wait for it to end.");
        hold.Release.SetResult();
        await writing;

        await Says(await GetAsync("/backup/download/nope"), HttpStatusCode.NotFound, "This save has expired or was downloaded already. Save again.");

        // Docker doesn't answer: nothing was sent yet, so the page is told.
        _host.Engine.InspectFails = _ => new HttpRequestException("Docker didn't answer.");
        await Says(await GetAsync($"/backup/download/{second.Id}"), HttpStatusCode.Conflict, "The save failed.");
        _host.Engine.InspectFails = null;

        // A dump that fails once the file has started: the download is cut off rather than looking whole.
        _host.Engine.AddImage("sha256:pg", "postgres:18", "postgres@sha256:" + new string('a', 64));
        _host.Engine.Registry["postgres:18"] = "sha256:" + new string('a', 64);
        _host.Engine.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=pw"], volumes: ["db-data:/var/lib/postgresql"]);
        _host.Engine.Exec = (_, command, _, _) => Task.FromResult<ExecResult?>(command[0] == "pg_dumpall" ? new ExecResult(1, "connection refused") : null);
        var items = await _backup.ItemsAsync();
        var third = await _backup.StartSaveAsync(new BackupChoice(items.Select(i => i.Id).ToHashSet(), false), BackupHost.Passphrase);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var response = await GetAsync($"/backup/download/{third.Id}");
            await response.Content.ReadAsByteArrayAsync();
        });
        Assert.Equal("The dump of db's roles failed (exit code 1): connection refused", _backup.Progress(third.Id)!.Problem);
    }

    private async Task<HttpResponseMessage> GetAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(User, "admin");
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    /// <summary>A download that waits once it's started, until the test lets it go on.</summary>
    private sealed class HeldStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Started.TrySetResult();
            await Release.Task;
            await base.WriteAsync(buffer, ct);
        }
    }

    // ---- the API's ----

    private async Task<HttpResponseMessage> ApiAsync(string app, string token, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/apps/{app}/upload") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private static MultipartFormDataContent Form(params (string Name, string? FileName, byte[] Content)[] parts)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, fileName, content) in parts)
            if (fileName is null) form.Add(new ByteArrayContent(content), name);
            else form.Add(new ByteArrayContent(content), name, fileName);
        return form;
    }

    private static async Task<(HttpStatusCode, string?)> ErrorOf(HttpResponseMessage response) =>
        (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())?["error"]?.GetValue<string>());

    [Fact]
    public async Task A_tokens_upload_is_refused_for_a_name_two_apps_share_an_app_that_isnt_uploaded_and_a_name_that_cant_be_one()
    {
        await _rig.AddAsync(new AppDefinition { Name = "twin", Slug = "twin-a", Source = AppSource.Upload, UploadName = "a.zip", UploadSha = new string('c', 64) });
        await _rig.AddAsync(new AppDefinition { Name = "twin", Slug = "twin-b", Source = AppSource.Upload, UploadName = "b.zip", UploadSha = new string('d', 64) });
        var operate = (await _tokens.CreateAsync("ci", ApiAccess.Operate, null)).Secret!;
        var admin = (await _tokens.CreateAsync("owner", ApiAccess.Admin, null)).Secret!;
        var zip = Zip(("index.html", "<p>hi</p>"));

        var (status, error) = await ErrorOf(await ApiAsync("twin", admin, Form(("file", "site.zip", zip))));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.StartsWith("More than one app is called twin", error);
        Assert.Equal((HttpStatusCode.Conflict, "orb isn't an uploaded app, so it takes no upload. Upload to a name no app has to make a new one."),
            await ErrorOf(await ApiAsync("gb-orb", admin, Form(("file", "site.zip", zip)))));
        Assert.Equal(HttpStatusCode.Forbidden, (await ErrorOf(await ApiAsync("brand-new", operate, Form(("file", "site.zip", zip))))).Item1);
        Assert.Equal((HttpStatusCode.BadRequest, "The name needs at least one letter or digit."), await ErrorOf(await ApiAsync("---", admin, Form(("file", "site.zip", zip)))));
        Assert.Equal((HttpStatusCode.BadRequest, "Send the archive as a form upload: curl -F file=@site.zip …."), await ErrorOf(await ApiAsync("site", operate, new ByteArrayContent(zip))));
        Assert.Equal((HttpStatusCode.BadRequest, "No file came with the upload: send it as file (curl -F file=@site.zip …)."),
            await ErrorOf(await ApiAsync("site", operate, Form(Field("message", "a new version"), Field("notes", "none")))));
    }

    [Fact]
    public async Task A_tokens_upload_says_when_the_app_is_being_deleted_or_the_disk_wont_take_it()
    {
        var operate = (await _tokens.CreateAsync("ci", ApiAccess.Operate, null)).Secret!;
        var zip = Zip(("index.html", "<p>hi</p>"));
        Deleting(_site);

        // A field before the file is passed over.
        Assert.Equal((HttpStatusCode.Conflict, "The app is being deleted, so it isn't deployed."),
            await ErrorOf(await ApiAsync("site", operate, Form(Field("message", "a new version"), ("file", "site.zip", zip)))));

        StagingIsAFile();
        var (status, error) = await ErrorOf(await ApiAsync("site", operate, Form(("file", "site.zip", zip))));
        Assert.Equal(HttpStatusCode.InsufficientStorage, status);
        Assert.StartsWith("The upload couldn't be written here: ", error);
    }
}
