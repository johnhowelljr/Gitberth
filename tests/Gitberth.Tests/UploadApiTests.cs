using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Gitberth.Agents;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Sources;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// POST /api/v1/apps/{name}/upload's access (B6), on an in-memory server: a new version of an app that runs one container
/// takes Operate, and a Compose app's takes Admin, since its Compose file runs as it's written. An Operate token is refused
/// there (403, in the audit log) before any of the upload is taken. A new version never changes what kind of app it is: a
/// Compose file in one sent to an app that runs one container leaves it one container.
/// </summary>
public sealed class UploadApiTests : IAsyncLifetime
{
    private const string Compose = "services:\n  web:\n    image: nginx:1.27\n    privileged: true\n    volumes:\n      - /:/host\n";

    private readonly AppsRig _rig = new();
    private readonly AuditLog _audit = new();
    private ApiTokens _tokens = default!;
    private WebApplication _app = default!;
    private HttpClient _client = default!;
    private int _single, _compose;

    public async Task InitializeAsync()
    {
        _single = await _rig.AddAsync(new AppDefinition { Name = "site", Slug = "site", Source = AppSource.Upload, UploadName = "site.zip", UploadSha = new string('a', 64) });
        _compose = await _rig.AddAsync(new AppDefinition
        {
            Name = "stack", Slug = "stack", Source = AppSource.Upload, ComposeFile = "compose.yaml", WebService = "web", UploadName = "stack.zip", UploadSha = new string('b', 64),
        });
        _tokens = new ApiTokens(_rig.Db, _rig.Settings, _audit);
        var store = new UploadStore(_rig.Options, NullLogger<UploadStore>.Instance);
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
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        builder.Services.AddAuthorization();
        builder.Services.AddGitberthAgents();
        builder.Services.AddSingleton(_tokens);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new UploadApps(store, _rig.Db, _rig.Apps, _rig.Actions, _rig.Catalog, new ProjectAnalyzer(), NullLogger<UploadApps>.Instance, audit: _audit));
        _app = builder.Build();
        _app.Use(AgentPaths.Middleware);
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.Use(AgentPaths.ActorMiddleware);
        UploadEndpoints.Map(_app);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _rig.Dispose();
    }

    private static byte[] ZipOf(params (string Path, string Text)[] entries)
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

    private async Task<HttpResponseMessage> UploadAsync(string app, string token, byte[] zip)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/apps/{app}/upload")
        {
            Content = new MultipartFormDataContent { { new ByteArrayContent(zip), "file", app + ".zip" } },
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private async Task<(string? Sha, string? ComposeFile, int Deploys)> StateAsync(int appId)
    {
        await using var db = await _rig.Db.CreateDbContextAsync();
        var row = await db.Apps.AsNoTracking().SingleAsync(a => a.Id == appId);
        return (row.UploadSha, row.ComposeFile, await db.Deployments.CountAsync(d => d.AppId == appId));
    }

    [Fact]
    public async Task An_operate_token_is_refused_a_compose_apps_new_version_and_an_admin_token_isnt()
    {
        var operate = (await _tokens.CreateAsync("ci", ApiAccess.Operate, null)).Secret!;
        var admin = (await _tokens.CreateAsync("owner", ApiAccess.Admin, null)).Secret!;
        var upload = ZipOf(("compose.yaml", Compose));

        var refused = await UploadAsync("stack", operate, upload);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var error = JsonNode.Parse(await refused.Content.ReadAsStringAsync())?["error"]?.GetValue<string>();
        Assert.Equal("The token ci has Operate access, and a new version of a Compose app (stack), which runs its Compose file as it's written, needs Admin. "
            + "A person can make a token with Admin access in Gitberth's Settings › AI agents and API.", error);
        Assert.Contains(_audit.Entries, e => e.Action == "auth.token.denied" && e.Target == "upload" && e.Actor.Name == "ci" && e.Summary.Contains("needs Admin"));
        // Nothing of it was taken: the app has the upload it had, and nothing deploys.
        Assert.Equal((new string('b', 64), "compose.yaml", 0), await StateAsync(_compose));

        var taken = await UploadAsync("stack", admin, upload);

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var body = JsonNode.Parse(await taken.Content.ReadAsStringAsync())!;
        Assert.False(body["created"]!.GetValue<bool>());
        var (sha, composeFile, deploys) = await StateAsync(_compose);
        Assert.Equal(body["upload"]!["sha"]!.GetValue<string>(), sha);
        Assert.Equal(("compose.yaml", 1), (composeFile, deploys));
    }

    [Fact]
    public async Task A_compose_file_in_a_single_containers_new_version_takes_operate_and_leaves_it_one_container()
    {
        var operate = (await _tokens.CreateAsync("ci", ApiAccess.Operate, null)).Secret!;

        var taken = await UploadAsync("site", operate, ZipOf(("compose.yaml", Compose), ("index.html", "<p>hi</p>")));

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var (sha, composeFile, deploys) = await StateAsync(_single);
        Assert.NotEqual(new string('a', 64), sha);
        Assert.Equal(((string?)null, 1), (composeFile, deploys));
        await using var db = await _rig.Db.CreateDbContextAsync();
        var row = await db.Apps.AsNoTracking().SingleAsync(a => a.Id == _single);
        Assert.False(row.IsCompose);
        Assert.Equal(AppSource.Upload, row.Source);
    }
}
