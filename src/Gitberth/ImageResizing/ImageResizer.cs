using System.Globalization;
using Gitberth.Data;
using Gitberth.Docker;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.ImageResizing;

/// <summary>Why the image helpers couldn't be made, in a sentence for people.</summary>
public sealed class ImageResizerException(string message) : Exception(message);

/// <summary>
/// Image resizing at /_vercel/image (vercel.json's images): two helper containers for the whole Gitberth, on its network,
/// nothing published on the host.
/// <list type="bullet">
/// <item>gitberth-images, the front (<see cref="ImageFrontServer"/>): Gitberth's own image (nothing to pull; made again when
/// Gitberth's image changes), as images.gitberth.internal:8080. Sites' nginx and the edge send it /_vercel/image; it checks
/// each request, fetches the image and keeps the answers. It runs as nobody, read-only, without capabilities.</item>
/// <item>gitberth-imgproxy, the resizer: imgproxy (<see cref="ProcessorImage"/>, pinned by its digest), as
/// imgproxy.gitberth.internal:8080, which fetches only the images the front holds for it, with limits against image bombs
/// (40 megapixels, 20 MB, 100 frames) and timeouts. It runs as nobody, read-only, without capabilities.</item>
/// </list>
/// Both are labelled as Gitberth's helpers (its lists, counts, charts and backups leave them out) and come back after a
/// reboot. They're made when a deploy of an app whose vercel.json has images succeeds (<see cref="EnsureAsync"/>), and the
/// keeper (<see cref="TidyAsync"/>, soon after Gitberth starts and every 10 minutes) makes them again when they're gone,
/// stopped or on another image, and removes them once no container here (and no app's image on a server) has images.
/// </summary>
public sealed class ImageResizer(IDockerCli docker, GitberthOptions options, SelfContainer self, ILogger<ImageResizer> logger,
    IDbContextFactory<GitberthDb>? dbFactory = null, TimeProvider? time = null)
{
    /// <summary>The front's container.</summary>
    public const string FrontContainer = "gitberth-images";

    /// <summary>imgproxy's container.</summary>
    public const string ProcessorContainer = "gitberth-imgproxy";

    /// <summary>The front's name on Gitberth's network.</summary>
    public const string FrontHost = "images.gitberth.internal";

    /// <summary>imgproxy's name on Gitberth's network.</summary>
    public const string ProcessorHost = "imgproxy.gitberth.internal";

    /// <summary>Where each of them answers HTTP.</summary>
    public const int FrontPort = 8080, ProcessorPort = 8080;

    /// <summary>The front's address, as sites' nginx and the edge reach it.</summary>
    public const string FrontUrl = "http://" + FrontHost + ":8080";

    /// <summary>imgproxy's address, as the front reaches it.</summary>
    public const string ProcessorUrl = "http://" + ProcessorHost + ":8080";

    /// <summary>imgproxy 4.0.27 (Apache-2.0), by its index digest (amd64 and arm64).</summary>
    public const string ProcessorImage = "ghcr.io/imgproxy/imgproxy:v4.0.27@sha256:16085e1d720e75f90df61eb4beaadb02726f32204a827419d38ccdf4d79301c4";

    /// <summary>Its image as people read it.</summary>
    public const string ProcessorImageText = "ghcr.io/imgproxy/imgproxy:v4.0.27";

    /// <summary>The front's gitberth.helper label.</summary>
    public const string FrontKind = "images";

    /// <summary>imgproxy's gitberth.helper label.</summary>
    public const string ProcessorKind = "imgproxy";

    /// <summary>The image the front was made from: Gitberth's own, by its ID.</summary>
    public const string ImageLabel = "gitberth.images-image";

    /// <summary>When a helper was made (seconds since 1970).</summary>
    public const string MadeLabel = "gitberth.images-made";

    /// <summary>The front's memory: 128 MB of kept images, up to 6 images of 20 MB at once, and .NET.</summary>
    public const string FrontMemory = "512m";

    /// <summary>imgproxy's memory: two images at once, of up to 40 megapixels.</summary>
    public const string ProcessorMemory = "768m";

    /// <summary>The front's CPUs (HelperCpus): its checks, fetches and cache, for every app with images.</summary>
    public const double FrontCpus = 1;

    /// <summary>imgproxy's CPUs (HelperCpus): one for each of its two workers, never every core the apps run on.</summary>
    public const double ProcessorCpus = 2;

    /// <summary>How long helpers no app needs are kept after they were made: a deploy may need them again at once.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    /// <summary>What the front is, after "This is" or "&lt;name&gt; is".</summary>
    public const string FrontWhat =
        "Gitberth's image front: it answers /_vercel/image for the apps whose vercel.json has images, checks each request as Vercel does, and keeps the resized images for a while. Gitberth makes it with such an app's deploy, and removes it when no app needs it.";

    /// <summary>What imgproxy is, after "This is" or "&lt;name&gt; is".</summary>
    public const string ProcessorWhat =
        "imgproxy, Gitberth's image resizer: it resizes the images Gitberth's image front hands it for /_vercel/image, and fetches nothing else. Gitberth makes it with such an app's deploy, and removes it when no app needs it.";

    /// <summary>imgproxy's settings: only the front's held images as sources, limits against image bombs, timeouts.</summary>
    public static readonly IReadOnlyList<(string Name, string Value)> ProcessorSettings =
    [
        ("IMGPROXY_BIND", ":8080"),
        ("IMGPROXY_ALLOWED_SOURCES", FrontUrl + ImageFrontServer.SourcePath),
        // The front's own address is private; the allowed sources above are the only URLs it fetches.
        ("IMGPROXY_ALLOW_PRIVATE_SOURCE_ADDRESSES", "true"),
        ("IMGPROXY_ALLOW_LOOPBACK_SOURCE_ADDRESSES", "false"),
        ("IMGPROXY_ALLOW_LINK_LOCAL_SOURCE_ADDRESSES", "false"),
        ("IMGPROXY_MAX_SRC_RESOLUTION", "40"),
        ("IMGPROXY_MAX_SRC_FILE_SIZE", SourceFetcher.MaxBytes.ToString(CultureInfo.InvariantCulture)),
        ("IMGPROXY_MAX_ANIMATION_FRAMES", "100"),
        ("IMGPROXY_DOWNLOAD_TIMEOUT", "5"),
        ("IMGPROXY_READ_REQUEST_TIMEOUT", "10"),
        ("IMGPROXY_TIMEOUT", "30"),
        ("IMGPROXY_WORKERS", "2"),
        ("IMGPROXY_REQUESTS_QUEUE_SIZE", "64"),
        ("IMGPROXY_MAX_CLIENTS", "128"),
        ("IMGPROXY_AUTO_ROTATE", "true"),
        ("IMGPROXY_STRIP_METADATA", "true"),
        ("IMGPROXY_USE_ETAG", "false"),
        ("IMGPROXY_LOG_LEVEL", "warn"),
    ];

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Whether routing JSON (a routes label, or what a deploy read) has images Gitberth serves.</summary>
    public static bool RoutesHaveImages(string? routesJson) => routesJson is not null && Detection.VercelRouting.Parse(routesJson).Images is not null;

    // ---- What needs them ----

    /// <summary>
    /// Whether anything needs the helpers: a container here (any state) whose image (or Compose web service) has images, or
    /// an app on a server whose image here does (its domains go through the edge, here).
    /// </summary>
    public async Task<bool> NeededAsync(CancellationToken ct = default)
    {
        var found = await docker.ContainerIdsAsync([$"label={ImageLabels.Images}"], ct);
        if (found.Ok && found.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > 0) return true;
        if (dbFactory is null) return false;
        List<string> images;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            images = await db.Apps.AsNoTracking().Where(a => a.EngineId != null && a.CurrentImage != null).Select(a => a.CurrentImage!).Distinct().ToListAsync(ct);
        foreach (var image in images)
            if (await docker.ImageLabelAsync(image, ImageLabels.Images, ct) is { Length: > 0 }) return true;
        return false;
    }

    // ---- Making them ----

    /// <summary>
    /// Makes sure both helpers run as they should: imgproxy's image pulled the first time; each left alone when it's right,
    /// started when it's only stopped, else made (again).
    /// </summary>
    /// <exception cref="ImageResizerException">One couldn't be made (Gitberth doesn't run in a container here, the image couldn't be pulled, Docker refused).</exception>
    public async Task EnsureAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureProcessorAsync(ct);
            await EnsureFrontAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether a container's image reference is <see cref="ProcessorImage"/> (Docker may keep it with or without its tag).</summary>
    internal static bool IsProcessorImage(string image) => image == ProcessorImage || image.EndsWith(ProcessorImage[ProcessorImage.IndexOf('@')..], StringComparison.Ordinal);

    private async Task EnsureProcessorAsync(CancellationToken ct)
    {
        var details = (await docker.InspectContainersAsync([ProcessorContainer], ct)).FirstOrDefault();
        if (details is not null && details.Labels.GetValueOrDefault(HostScanHelper.Label) != ProcessorKind)
            throw new ImageResizerException($"There's a container called {ProcessorContainer} that isn't Gitberth's image resizer: Gitberth leaves it alone.");
        if (details is not null && IsProcessorImage(details.Image))
        {
            if (details.Running) return;
            var start = await docker.StartAsync(ProcessorContainer, ct);
            if (start.Ok) return;
            logger.LogWarning("{Container} didn't start ({Why}): it's made again", ProcessorContainer, Words(start));
        }
        if (details is not null)
        {
            var removed = await docker.RemoveAsync(ProcessorContainer, ct);
            if (!removed.Ok && await docker.ContainerExistsAsync(ProcessorContainer, ct)) throw new ImageResizerException($"{ProcessorContainer} couldn't be made again ({Words(removed)}).");
        }
        if (!await docker.ImageExistsAsync(ProcessorImage, ct))
        {
            var pull = await docker.PullAsync(ProcessorImage, null, new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
            if (!pull.Ok) throw new ImageResizerException($"Its image {ProcessorImageText} couldn't be pulled ({Words(pull)}).");
        }
        await NetworkAsync(ct);
        var r = await docker.RunContainerAsync(ProcessorRunArgs(options.Network, _time.GetUtcNow(), await docker.GetLogOptionsAsync(ct)), new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
        if (!r.Ok)
        {
            await docker.RemoveAsync(ProcessorContainer, CancellationToken.None);
            throw new ImageResizerException($"{ProcessorContainer} couldn't be made ({Words(r)}).");
        }
        logger.LogInformation("Made {Container}, the image resizer", ProcessorContainer);
    }

    /// <summary>
    /// imgproxy's docker run: the pinned image, labelled as Gitberth's helper; back after a reboot; on Gitberth's network as
    /// imgproxy.gitberth.internal, nothing published; nobody's user, a read-only root with a small /tmp, no capabilities or
    /// new privileges, 768 MiB, 2 CPUs and 256 processes at most; its settings (<see cref="ProcessorSettings"/>).
    /// </summary>
    internal static List<string> ProcessorRunArgs(string network, DateTimeOffset made, IReadOnlyList<string> logOptions)
    {
        List<string> args =
        [
            "run", "-d", "--name", ProcessorContainer,
            "--label", $"{HostScanHelper.Label}={ProcessorKind}", "--label", $"{MadeLabel}={made.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}",
            "--restart", "unless-stopped",
            "--network", network, "--network-alias", ProcessorHost,
            "--user", "65534:65534", "--read-only", "--tmpfs", "/tmp:size=64m", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--memory", ProcessorMemory, "--cpus", HelperCpus.Of(ProcessorCpus), "--pids-limit", "256",
        ];
        foreach (var (name, value) in ProcessorSettings) args.AddRange(["-e", $"{name}={value}"]);
        foreach (var option in logOptions) args.AddRange(["--log-opt", option]);
        args.Add(ProcessorImage);
        return args;
    }

    private async Task EnsureFrontAsync(CancellationToken ct)
    {
        var image = await self.OwnImageAsync(ct)
            ?? throw new ImageResizerException("The image front runs Gitberth's own image, and Gitberth isn't running in a container here.");
        var details = (await docker.InspectContainersAsync([FrontContainer], ct)).FirstOrDefault();
        if (details is not null && details.Labels.GetValueOrDefault(HostScanHelper.Label) != FrontKind)
            throw new ImageResizerException($"There's a container called {FrontContainer} that isn't Gitberth's image front: Gitberth leaves it alone.");
        if (details is not null && (details.ImageId == image || details.Labels.GetValueOrDefault(ImageLabel) == image))
        {
            if (details.Running) return;
            var start = await docker.StartAsync(FrontContainer, ct);
            if (start.Ok) return;
            logger.LogWarning("{Container} didn't start ({Why}): it's made again", FrontContainer, Words(start));
        }
        if (details is not null)
        {
            var removed = await docker.RemoveAsync(FrontContainer, ct);
            if (!removed.Ok && await docker.ContainerExistsAsync(FrontContainer, ct)) throw new ImageResizerException($"{FrontContainer} couldn't be made again ({Words(removed)}).");
        }
        await NetworkAsync(ct);
        var run = FrontRunArgs(options.Network, image, _time.GetUtcNow(), await docker.ImageVolumesAsync(image, ct), await docker.GetLogOptionsAsync(ct));
        var r = await docker.RunContainerAsync(run, new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
        if (!r.Ok)
        {
            await docker.RemoveAsync(FrontContainer, CancellationToken.None);
            throw new ImageResizerException($"{FrontContainer} couldn't be made ({Words(r)}).");
        }
        logger.LogInformation("Made {Container}, the image front", FrontContainer);
    }

    /// <summary>
    /// The front's docker run: Gitberth's own image by its ID, labelled as Gitberth's helper; back after a reboot; on
    /// Gitberth's network as images.gitberth.internal, nothing published; nobody's user, a read-only root (a tmpfs for /tmp
    /// and for each VOLUME of the image, so no volume is made), no capabilities or new privileges; 512 MiB, 1 CPU and 256 processes.
    /// </summary>
    internal static List<string> FrontRunArgs(string network, string image, DateTimeOffset made, IReadOnlyList<string> imageVolumes, IReadOnlyList<string> logOptions)
    {
        List<string> args =
        [
            "run", "-d", "--name", FrontContainer,
            "--label", $"{HostScanHelper.Label}={FrontKind}", "--label", $"{ImageLabel}={image}",
            "--label", $"{MadeLabel}={made.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}",
            "--restart", "unless-stopped", "--pull", "never",
            "--network", network, "--network-alias", FrontHost,
            "--user", "65534:65534", "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--memory", FrontMemory, "--cpus", HelperCpus.Of(FrontCpus), "--pids-limit", "256",
            "--tmpfs", "/tmp:size=16m",
        ];
        foreach (var volume in imageVolumes.Where(v => v != "/tmp").Distinct(StringComparer.Ordinal)) args.AddRange(["--tmpfs", $"{volume}:size=1m"]);
        args.AddRange(
        [
            "-e", $"{ImageFrontServer.ProcessorVariable}={ProcessorUrl}", "-e", $"{ImageFrontServer.SelfVariable}={FrontUrl}",
            "-e", "ASPNETCORE_HTTP_PORTS=", "-e", "ASPNETCORE_URLS=", "-e", "HOME=/tmp", "-e", "DOTNET_EnableDiagnostics=0", "-e", "DOTNET_gcServer=0",
        ]);
        foreach (var option in logOptions) args.AddRange(["--log-opt", option]);
        args.AddRange(["--entrypoint", "dotnet", image, "Gitberth.dll", ImageFrontServer.Flag]);
        return args;
    }

    // Gitberth's network, made when it isn't there; one Docker won't make is a reason the helpers can't be made.
    private async Task NetworkAsync(CancellationToken ct)
    {
        try
        {
            await docker.EnsureNetworkAsync(ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new ImageResizerException(ex.Message);
        }
    }

    // ---- Tidying ----

    /// <summary>
    /// The keeper's turn: while anything needs them (<see cref="NeededAsync"/>), both made again when missing, stopped or on
    /// another image; with nothing, each older than <see cref="Grace"/> removed. Only containers labelled as Gitberth's image
    /// helpers, by their names, are ever touched.
    /// </summary>
    public async Task TidyAsync(CancellationToken ct = default)
    {
        if (await NeededAsync(ct))
        {
            try
            {
                await EnsureAsync(ct);
            }
            catch (ImageResizerException ex)
            {
                logger.LogWarning("Image resizing's helpers couldn't be made: {Why}", ex.Message);
            }
            return;
        }
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var (name, kind) in new[] { (FrontContainer, FrontKind), (ProcessorContainer, ProcessorKind) })
            {
                var details = (await docker.InspectContainersAsync([name], ct)).FirstOrDefault();
                if (details is null || details.Labels.GetValueOrDefault(HostScanHelper.Label) != kind) continue;
                if (long.TryParse(details.Labels.GetValueOrDefault(MadeLabel), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
                    && _time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(at) < Grace) continue;
                var removed = await docker.RemoveAsync(name, ct);
                if (removed.Ok) logger.LogInformation("Removed {Container}: no app needs image resizing any more", name);
                else logger.LogWarning("Removing {Container} failed: {Why}", name, Words(removed));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Words(ProcessResult r) =>
        r.ErrorText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("Run 'docker", StringComparison.Ordinal))?.TrimEnd('.')
        ?? $"exit code {r.ExitCode.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// Keeps image resizing's helpers as the apps need them (<see cref="ImageResizer.TidyAsync"/>): soon after Gitberth starts
/// (after an update, so the front is made again on the new image), then every <see cref="Every"/>.
/// </summary>
public sealed class ImageResizerKeeper(ImageResizer resizer, ILogger<ImageResizerKeeper> logger) : BackgroundService
{
    /// <summary>How long after Gitberth starts the first look comes (shorter in tests).</summary>
    internal TimeSpan FirstAfter { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>How often it looks after the first (shorter in tests).</summary>
    internal TimeSpan Every { get; init; } = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstAfter, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await resizer.TidyAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Looking after image resizing's helpers failed");
            }
            try
            {
                await Task.Delay(Every, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
