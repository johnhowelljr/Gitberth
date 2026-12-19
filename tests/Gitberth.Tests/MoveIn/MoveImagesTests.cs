using Gitberth.Apps;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.MoveIn;
using Gitberth.Network;
using Gitberth.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// A host's service that runs an image, made as New app › Registry image makes an app (AppCreator over its stand-ins):
/// the service's variables, port, health path, limits and volumes, where it came from, created without being started;
/// and an image whose registry wants a sign-in Gitberth doesn't have refused before anything's made.
/// </summary>
public sealed class MoveImagesTests : IDisposable
{
    private readonly ImageKit.Db _db = new();
    private readonly ImageKit.Engine _engine = new();
    private readonly ImageKit.CreateSteps _steps = new();

    public void Dispose() => _db.Dispose();

    private (MoveImages Maker, AppCreator Creator) Maker()
    {
        var images = ImageKit.Images(_engine, _db);
        var creator = new AppCreator(_steps, images, new GitberthOptions { DataDir = Path.GetTempPath(), Network = "gitberth" }, NullLogger<AppCreator>.Instance);
        return (new MoveImages(creator, images), creator);
    }

    private static readonly MovedFrom From = new(HostKind.Railway, "store", "api", new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc));

    [Fact]
    public async Task A_service_that_ran_an_image_is_made_as_new_app_makes_one_with_what_it_had_and_isnt_started()
    {
        // The image exposes 80 and 9000 and keeps /var/cache; the service listened on 8080.
        _engine.Add(ImageKit.Image(ImageKit.Id('7'), ["ghcr.io/acme/api:2"], exposed: ["80/tcp", "9000/tcp"], volumes: ["/var/cache"],
            env: ["PATH=/usr/bin:/bin", "MODE=image"]));
        var (maker, _) = Maker();
        var made = await maker.CreateAsync(new ServiceImage("api", "ghcr.io/acme/api:2")
        {
            Env = [new EnvSetting("MODE", "production"), new EnvSetting("API_TOKEN", "token-value-not-real", Secret: true)],
            Port = 8080, HealthPath = "/up", MemoryMb = 512, Cpus = 0.5, Volumes = [new GitAppVolume("data", "/data")],
        }, From, default);

        Assert.Equal((1, "api", "gb-api", "api"), (made.AppId, made.Name, made.Key, made.Slug));
        Assert.Contains("not started yet", made.Message);
        // Created, not started: no first-start checks yet, and its row wants it stopped until the move starts it.
        var request = Assert.Single(_steps.Requests);
        Assert.False(request.Start);
        var row = Assert.Single(_steps.Rows);
        Assert.True(row.Stopped);
        Assert.Equal(From, MovedFrom.FromJson(row.MovedFrom));
        Assert.Equal(("ghcr.io/acme/api:2", AppSource.Registry, 8080, "/up"), (row.ImageRef, row.Source, row.Options.WebPort, row.Options.HealthCheckPath));
        Assert.Contains("API_TOKEN", row.Options.SecretKeys);

        var settings = request.Settings;
        // Its variables over the image's own; its port the only one on the LAN, the image's others inside.
        Assert.Contains(settings.Env, e => e is { Key: "MODE", Value: "production", FromImage: false });
        Assert.Contains(settings.Env, e => e is { Key: "API_TOKEN", Secret: true });
        Assert.Equal(PortAccess.Lan, settings.Ports.Single(p => p.ContainerPort == 8080).Access);
        Assert.NotNull(settings.Ports.Single(p => p.ContainerPort == 8080).HostPort);
        Assert.All(settings.Ports.Where(p => p.ContainerPort != 8080), p => Assert.Equal(PortAccess.Internal, p.Access));
        // Its limits; a named volume at its folder, the image's own kept.
        Assert.Equal((512L * 1024 * 1024, 0.5), (settings.Resources.MemoryBytes, settings.Resources.Cpus));
        Assert.Contains(settings.Mounts, m => m is { Kind: MountKind.Volume, Source: "gb-api-data", Target: "/data" });
        Assert.Contains(settings.Mounts, m => m.Target == "/var/cache");
    }

    [Fact]
    public async Task A_private_service_keeps_its_port_inside_and_a_worker_has_none()
    {
        _engine.Add(ImageKit.Image(ImageKit.Id('8'), ["acme/queue:1"], exposed: ["3000/tcp"]));
        var (maker, _) = Maker();

        await maker.CreateAsync(new ServiceImage("queue-api", "acme/queue:1") { Port = 3000, Private = true }, From, default);
        await maker.CreateAsync(new ServiceImage("queue-worker", "acme/queue:1") { Worker = true, Port = 3000 }, From, default);

        Assert.Equal([PortAccess.Internal], _steps.Requests[0].Settings.Ports.Select(p => p.Access));
        Assert.Equal(3000, _steps.Rows[0].Options.WebPort);
        Assert.Equal([PortAccess.Internal], _steps.Requests[1].Settings.Ports.Select(p => p.Access));
        Assert.Null(_steps.Rows[1].Options.WebPort);
    }

    [Fact]
    public async Task An_image_whose_registry_wants_a_sign_in_gitberth_doesnt_have_is_refused_before_anything_is_made()
    {
        var reference = ImageReference.Parse("ghcr.io/acme/private-api:3")!;
        _engine.Distribution[reference.Canonical] = () => throw new DockerApiException(401, "unauthorized: authentication required");
        var (maker, _) = Maker();

        var refused = await Assert.ThrowsAsync<GitAppException>(() => maker.CreateAsync(new ServiceImage("api", "ghcr.io/acme/private-api:3"), From, default));

        Assert.Equal("ghcr.io wants a sign-in for ghcr.io/acme/private-api:3 (or doesn't have it), and Gitberth has none for it: "
            + "add the registry in Settings › Registries, then New app › Registry image.", refused.Message);
        Assert.Empty(_steps.Rows);
        Assert.Empty(_steps.Requests);
        Assert.DoesNotContain(_engine.Calls, c => c.StartsWith("pull", StringComparison.Ordinal));

        // Not an image reference at all: said, nothing made.
        var bad = await Assert.ThrowsAsync<GitAppException>(() => maker.CreateAsync(new ServiceImage("api", "Not An Image!"), From, default));
        Assert.Equal(ImageService.NotAReference("Not An Image!"), bad.Message);
    }

    [Fact]
    public async Task A_create_the_engine_refuses_is_said_with_why_and_leaves_no_row()
    {
        _engine.Add(ImageKit.Image(ImageKit.Id('9'), ["acme/web:1"], exposed: ["8080/tcp"]));
        _steps.EngineBlocks = "Another change of gb-web is running.";
        var (maker, _) = Maker();

        var refused = await Assert.ThrowsAsync<GitAppException>(() => maker.CreateAsync(new ServiceImage("web", "acme/web:1"), From, default));

        Assert.Contains("Another change of gb-web is running.", refused.Message);
        Assert.Equal([1], _steps.Discarded);
    }
}
