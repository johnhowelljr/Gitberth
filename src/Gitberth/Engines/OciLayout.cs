using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gitberth.Docker;

namespace Gitberth.Engines;

/// <summary>
/// An image on this host as an OCI image layout (oci-layout, index.json and blobs/sha256), which a build can be handed as a
/// named build context (<see cref="EngineBuilds.BaseContext"/>): how a BuildKit container that can't see the engine's images
/// (Podman's, where buildx builds in a container of its own) still builds FROM one only this host has. Made from docker
/// save's archive: its config and its layers (uncompressed tars) become the layout's blobs as they are, so the image is
/// the same image, with the same layers and the same ID.
/// </summary>
public static class OciLayout
{
    /// <summary>
    /// Saves <paramref name="reference"/> with docker save into <paramref name="dir"/> (made, and emptied first) and turns it
    /// into an OCI layout there. Returns the layout's folder; throws an <see cref="InvalidOperationException"/> with why when
    /// docker save failed or its archive can't be read.
    /// </summary>
    public static async Task<string> SaveAsync(IDockerCli cli, string reference, string dir, CancellationToken ct)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        var archive = Path.Combine(dir, "image.tar");
        var saved = await cli.SaveImageAsync(reference, archive, processOptions: new ProcessOptions { MaxCapture = 64 * 1024 }, ct: ct);
        if (!saved.Ok) throw new InvalidOperationException($"docker save {reference} failed: {saved.ErrorText.Split('\n')[0].TrimEnd('.')}");
        var unpacked = Path.Combine(dir, "archive");
        Directory.CreateDirectory(unpacked);
        await TarFile.ExtractToDirectoryAsync(archive, unpacked, overwriteFiles: true, ct);
        File.Delete(archive);
        var layout = Path.Combine(dir, "layout");
        await FromArchiveAsync(unpacked, layout, reference, ct);
        Directory.Delete(unpacked, recursive: true);
        return layout;
    }

    /// <summary>
    /// docker save's archive at <paramref name="file"/> made an OCI image archive (an OCI layout in one tar) where it isn't one
    /// yet: what a Proxmox server makes a container from. Docker 25 and later save an OCI layout already (Docker's own
    /// manifest.json beside it), and it's left as it is; Podman's Docker API saves Docker's older archive (each layer a
    /// tar of its own, no index.json), which a server would unpack as a container's files and fail to start (Podman 6.2.1,
    /// Proxmox VE 9.1), so it's turned into one, its layers and config the same blobs. Returns whether it was.
    /// </summary>
    public static async Task<bool> MakeOciArchiveAsync(string file, string reference, CancellationToken ct)
    {
        await using (var stream = File.OpenRead(file))
        await using (var reader = new TarReader(stream))
            while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
                if (entry.Name.TrimStart('.', '/') == "oci-layout") return false;
        var work = file + ".oci";
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        var unpacked = Path.Combine(work, "archive");
        var layout = Path.Combine(work, "layout");
        Directory.CreateDirectory(unpacked);
        try
        {
            await TarFile.ExtractToDirectoryAsync(file, unpacked, overwriteFiles: true, ct);
            await FromArchiveAsync(unpacked, layout, reference, ct);
            File.Delete(file);
            await TarFile.CreateFromDirectoryAsync(layout, file, includeBaseDirectory: false, ct);
            return true;
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    /// <summary>
    /// docker save's archive, unpacked in <paramref name="archive"/> (its manifest.json names the config and the layers),
    /// as an OCI layout in <paramref name="layout"/>: the files are moved into blobs/sha256 under their digests, and the
    /// layout's one manifest is named <paramref name="reference"/>.
    /// </summary>
    internal static async Task FromArchiveAsync(string archive, string layout, string reference, CancellationToken ct)
    {
        var manifestPath = Path.Combine(archive, "manifest.json");
        if (!File.Exists(manifestPath)) throw new InvalidOperationException("docker save's archive has no manifest.json");
        var entry = (JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, ct)) as JsonArray)?.FirstOrDefault() as JsonObject
            ?? throw new InvalidOperationException("docker save's manifest.json names no image");
        var config = (string?)entry["Config"] ?? throw new InvalidOperationException("docker save's manifest.json names no config");
        var layers = (entry["Layers"] as JsonArray ?? []).Select(l => (string?)l ?? "").ToList();
        var blobs = Path.Combine(layout, "blobs", "sha256");
        Directory.CreateDirectory(blobs);
        // What each file of the archive became, by its path once links are followed: an entry that names a file another one
        // named already (a layer listed twice, or a link to the file of a layer that's there twice) is that blob again, as the
        // file itself is in the layout by then.
        var made = new Dictionary<string, (string Digest, long Size, bool Gzip)>(StringComparer.Ordinal);

        async Task<JsonObject> BlobAsync(string relative, string mediaType)
        {
            var root = Path.GetFullPath(archive) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(archive, relative));
            // An older archive's layer.tar can be a link to the layer's own file: the file itself is what's moved.
            if (new FileInfo(path).LinkTarget is not null && new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) is { } linked)
                path = linked.FullName;
            if (!made.TryGetValue(path, out var blob))
            {
                if (!path.StartsWith(root, StringComparison.Ordinal) || !File.Exists(path))
                    throw new InvalidOperationException($"docker save's archive has no {relative}");
                string digest;
                bool gzip;
                await using (var stream = File.OpenRead(path))
                {
                    gzip = stream.ReadByte() == 0x1f && stream.ReadByte() == 0x8b;
                    stream.Position = 0;
                    digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
                }
                var size = new FileInfo(path).Length;
                var target = Path.Combine(blobs, digest);
                // Two files of one archive can hold the same bytes: the blob is made once.
                if (!File.Exists(target)) File.Move(path, target);
                made[path] = blob = (digest, size, gzip);
            }
            return new JsonObject
            {
                ["mediaType"] = blob.Gzip && mediaType == LayerType ? mediaType + "+gzip" : mediaType,
                ["digest"] = "sha256:" + blob.Digest,
                ["size"] = blob.Size,
            };
        }

        var configBlob = await BlobAsync(config, "application/vnd.oci.image.config.v1+json");
        var layerBlobs = new JsonArray();
        foreach (var layer in layers) layerBlobs.Add(await BlobAsync(layer, LayerType));
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = ManifestType,
            ["config"] = configBlob,
            ["layers"] = layerBlobs,
        }.ToJsonString();
        var manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifest);
        var manifestDigest = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        await File.WriteAllBytesAsync(Path.Combine(blobs, manifestDigest), manifestBytes, ct);
        var index = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = "application/vnd.oci.image.index.v1+json",
            ["manifests"] = new JsonArray(new JsonObject
            {
                ["mediaType"] = ManifestType,
                ["digest"] = "sha256:" + manifestDigest,
                ["size"] = manifestBytes.Length,
                ["annotations"] = new JsonObject { ["org.opencontainers.image.ref.name"] = reference },
            }),
        };
        await File.WriteAllTextAsync(Path.Combine(layout, "index.json"), index.ToJsonString(), ct);
        await File.WriteAllTextAsync(Path.Combine(layout, "oci-layout"), """{"imageLayoutVersion":"1.0.0"}""", ct);
    }

    private const string ManifestType = "application/vnd.oci.image.manifest.v1+json";

    private const string LayerType = "application/vnd.oci.image.layer.v1.tar";
}
