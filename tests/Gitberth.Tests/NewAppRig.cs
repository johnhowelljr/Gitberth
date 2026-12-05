using System.Net;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Network;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// New app as the app shows it, on <see cref="PageRig"/>: the images Docker has, the registries' answers and the pulls in
/// memory (ImageKit's engine, each call able to fail or wait), and the create's own steps (the slug, the row, the change
/// engine) as a test holds or fails them. The page, its sources and AppCreator share one ImageService and RegistryService.
/// </summary>
internal sealed class NewAppRig : IAsyncDisposable
{
    public NewAppRig()
    {
        Engine = new HeldImages(Docker);
        Registries = new RegistryService(Page.Rig.Db, Page.Rig.Protector, Engine);
        Images = new ImageService(Engine, Registries, Page.Rig.Options, Page.Http, NullLogger<ImageService>.Instance, Page.Rig.Db)
        {
            ReadDisk = () => DiskFails is { } fails ? throw fails : Disk,
        };
        Creator = new AppCreator(Steps, Images, Page.Rig.Options, NullLogger<AppCreator>.Instance, Page.Audit);
        Page.Services.AddSingleton(Registries);
        Page.Services.AddSingleton(Images);
        Page.Services.AddSingleton(Creator);
    }

    public PageRig Page { get; } = new();

    /// <summary>Docker's images, the registries' answers (Distribution) and the pulls.</summary>
    public ImageKit.Engine Docker { get; } = new();

    public HeldImages Engine { get; }

    public HeldSteps Steps { get; } = new();

    public RegistryService Registries { get; }

    public ImageService Images { get; }

    public AppCreator Creator { get; }

    /// <summary>Docker's disk as the plan reads it.</summary>
    public DiskSpace Disk { get; set; } = ImageKit.Plenty;

    /// <summary>Reading Docker's disk fails with this (the plan can't be worked out).</summary>
    public Exception? DiskFails { get; set; }

    /// <summary>An image on the host: its tags, what it exposes and declares, made <paramref name="daysAgo"/> days ago.</summary>
    public JsonObject Image(char id, string[] tags, string[]? exposed = null, string[]? volumes = null, string[]? env = null, int daysAgo = 3) =>
        Docker.Add(ImageKit.Image(ImageKit.Id(id), tags, exposed: exposed, volumes: volumes, env: env,
            created: DateTime.UtcNow.AddDays(-daysAgo).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>New app, opened at the address given (apps/new?…).</summary>
    public IRenderedComponent<Gitberth.Components.NewApp.NewAppPage> Open(string address = "apps/new")
    {
        Page.Nav.NavigateTo(address);
        return Page.Show<Gitberth.Components.NewApp.NewAppPage>();
    }

    /// <summary>
    /// Docker makes the networks it's asked for (POST /networks/create), as a plain bridge: they're listed from then on.
    /// </summary>
    public void NetworksCanBeMade() => Page.Rig.Engine.Answers = request =>
    {
        if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/networks/create", StringComparison.Ordinal)) return null;
        var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
        var name = (string)body["Name"]!;
        lock (Page.Rig.Engine.Networks)
            Page.Rig.Engine.Networks.Add(new JsonObject
            {
                ["Name"] = name, ["Id"] = new string('9', 64), ["Created"] = "2026-12-04T09:00:00Z", ["Scope"] = "local", ["Driver"] = "bridge",
                ["IPAM"] = new JsonObject { ["Driver"] = "default", ["Config"] = new JsonArray(new JsonObject { ["Subnet"] = "172.30.0.0/16", ["Gateway"] = "172.30.0.1" }) },
                ["Internal"] = false, ["Labels"] = new JsonObject { ["gitberth.managed"] = "true" },
            });
        return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"Id":"made"}""", System.Text.Encoding.UTF8, "application/json") };
    };

    /// <summary>What the page says, as a reader reads it: each of its top elements' text in turn.</summary>
    public static string Text<T>(IRenderedComponent<T> cut) where T : IComponent =>
        string.Join(' ', cut.Nodes.OfType<IElement>().Select(PageRig.Text));

    public async ValueTask DisposeAsync() => await Page.DisposeAsync();
}

/// <summary>Docker's image calls in memory (ImageKit's engine), each able to fail or wait as a test says.</summary>
internal sealed class HeldImages(ImageKit.Engine inner) : IImageEngine
{
    /// <summary>GET /images/json fails with this.</summary>
    public Exception? ListFails { get; set; }

    /// <summary>An image's inspect fails with what this gives for its name (null: answered).</summary>
    public Func<string, Exception?>? InspectFails { get; set; }

    /// <summary>Awaited before the registry answers for a reference.</summary>
    public Func<Task>? BeforeDistribution { get; set; }

    /// <summary>Awaited before GET /info answers, with the caller's token.</summary>
    public Func<CancellationToken, Task>? BeforeInfo { get; set; }

    /// <summary>GET /info fails (the host's platform and log driver can't be read).</summary>
    public bool InfoFails { get; set; }

    public Task<JsonArray> ListImagesAsync(CancellationToken ct) => ListFails is { } e ? Task.FromException<JsonArray>(e) : inner.ListImagesAsync(ct);

    public Task<JsonArray> ListContainersAsync(CancellationToken ct) => inner.ListContainersAsync(ct);

    public Task<JsonObject?> InspectImageAsync(string nameOrId, CancellationToken ct) =>
        InspectFails?.Invoke(nameOrId) is { } e ? Task.FromException<JsonObject?>(e) : inner.InspectImageAsync(nameOrId, ct);

    public async Task<JsonObject> DistributionAsync(string reference, string? registryAuth, CancellationToken ct)
    {
        if (BeforeDistribution is { } before) await before();
        return await inner.DistributionAsync(reference, registryAuth, ct);
    }

    public IAsyncEnumerable<JsonObject> PullAsync(string fromImage, string tagOrDigest, string? platform, string? registryAuth, CancellationToken ct) =>
        inner.PullAsync(fromImage, tagOrDigest, platform, registryAuth, ct);

    public Task<JsonObject> AuthAsync(JsonObject credentials, CancellationToken ct) => inner.AuthAsync(credentials, ct);

    public Task<JsonArray> RemoveImageAsync(string idOrName, CancellationToken ct) => inner.RemoveImageAsync(idOrName, ct);

    public async Task<JsonObject> InfoAsync(CancellationToken ct)
    {
        if (BeforeInfo is { } before) await before(ct);
        if (InfoFails) throw new DockerApiException(500, "Docker didn't say what it runs on.");
        return await inner.InfoAsync(ct);
    }
}

/// <summary>ImageKit's create steps, with the row held at a gate and the change engine's job as a test gives it.</summary>
internal sealed class HeldSteps : ICreateSteps
{
    public ImageKit.CreateSteps Inner { get; } = new();

    /// <summary>The row isn't written until this completes.</summary>
    public TaskCompletionSource? RowGate { get; set; }

    /// <summary>The change engine's job for the plan; the inner steps' (done at once) when null.</summary>
    public Func<PortChangePlan, PortChangeJob>? Engine { get; set; }

    public Task<NetworkName> ChooseSlugAsync(string name, CancellationToken ct) => Inner.ChooseSlugAsync(name, ct);

    public Task<string> LanHostAsync(CancellationToken ct) => Inner.LanHostAsync(ct);

    public Task<IReadOnlyList<HostPortUse>> HostPortsAsync(CancellationToken ct) => Inner.HostPortsAsync(ct);

    public Task<int> SuggestAsync(int containerPort, string protocol, IEnumerable<int> alsoTaken, CancellationToken ct) =>
        Inner.SuggestAsync(containerPort, protocol, alsoTaken, ct);

    public Task<IReadOnlySet<string>> NetworksAsync(CancellationToken ct) => Inner.NetworksAsync(ct);

    public async Task<AppDefinition> AddAsync(NewAppRow row, CancellationToken ct)
    {
        if (RowGate is { } gate) await gate.Task;
        return await Inner.AddAsync(row, ct);
    }

    public Task SyncAsync(int appId, CancellationToken ct) => Inner.SyncAsync(appId, ct);

    public Task<PortChangePlan> PlanCreateAsync(NewContainerRequest request, CancellationToken ct) => Inner.PlanCreateAsync(request, ct);

    public PortChangeJob Start(PortChangePlan plan) => Engine?.Invoke(plan) ?? Inner.Start(plan);

    public Task RememberAsync(string container, string network, string? alias, string? ipv4, CancellationToken ct) =>
        Inner.RememberAsync(container, network, alias, ipv4, ct);

    public Task ActivityAsync(string container, int? appId, ActivityKind kind, string text, ActivityTone tone, CancellationToken ct) =>
        Inner.ActivityAsync(container, appId, kind, text, tone, ct);

    public Task DiscardAsync(int appId, CancellationToken ct) => Inner.DiscardAsync(appId, ct);

    public Task<bool> ExistsAsync(string container, CancellationToken ct) => Inner.ExistsAsync(container, ct);

    public Task<UpdatePolicy> DefaultPolicyAsync(CancellationToken ct) => Inner.DefaultPolicyAsync(ct);
}
