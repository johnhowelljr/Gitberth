using System.Text.Json;

namespace Gitberth.Detection;

/// <summary>The parts of a vercel.json that say how an app is built, so Gitberth can build it the same way.</summary>
internal sealed record VercelConfig(string? InstallCommand, string? BuildCommand, string? OutputDirectory, string? Framework)
{
    internal const string InstallField = "install", BuildField = "build", OutputField = "output", FrameworkField = "framework";

    /// <summary>The fields the app's build settings filled in where the vercel.json says nothing (<see cref="With"/>), by those names.</summary>
    public IReadOnlySet<string> FromSettings { get; init; } = new HashSet<string>();

    /// <summary>The fields the app's netlify.toml filled in where the vercel.json says nothing (its build command and publish folder).</summary>
    public IReadOnlySet<string> FromNetlify { get; init; } = new HashSet<string>();

    /// <summary>Where a field came from, as the Evidence lines say it.</summary>
    public bool Settled(string field) => FromSettings.Contains(field);

    /// <summary>The field came from the app's netlify.toml.</summary>
    public bool FromToml(string field) => FromNetlify.Contains(field);

    /// <summary>
    /// The folder's vercel.json (<paramref name="file"/>, or none) with what it doesn't set taken from the app's build
    /// settings, as Vercel's dashboard fills in what vercel.json leaves out. Null when neither says anything.
    /// </summary>
    public static VercelConfig? With(VercelConfig? file, Apps.BuildSettings? settings) => With(file, null, settings);

    /// <summary>
    /// The same with the app's netlify.toml between them: what the vercel.json doesn't set, netlify.toml's build command and
    /// publish folder fill in (a field the repo's vercel.json sets still wins: it was read first, before netlify.toml was
    /// read at all), and the build settings fill in what neither file says, as a host's dashboard does.
    /// </summary>
    public static VercelConfig? With(VercelConfig? file, NetlifyConfig? netlify, Apps.BuildSettings? settings)
    {
        if (settings is null && netlify is null) return file;
        var fromSettings = new HashSet<string>(StringComparer.Ordinal);
        var fromNetlify = new HashSet<string>(StringComparer.Ordinal);
        string? Pick(string? own, string? toml, string? fallback, string field)
        {
            if (own is not null) return own;
            if (toml is not null)
            {
                fromNetlify.Add(field);
                return toml;
            }
            if (fallback is not null) fromSettings.Add(field);
            return fallback;
        }
        var merged = new VercelConfig(Pick(file?.InstallCommand, null, settings?.InstallCommand, InstallField),
            Pick(file?.BuildCommand, netlify?.Command, settings?.BuildCommand, BuildField),
            Pick(file?.OutputDirectory, netlify?.Publish, settings?.OutputDirectory, OutputField),
            Pick(file?.Framework, null, settings?.Framework, FrameworkField));
        return fromSettings.Count == 0 && fromNetlify.Count == 0 ? file : merged with { FromSettings = fromSettings, FromNetlify = fromNetlify };
    }

    /// <summary>The folder's vercel.json, or null when it has none or the file describes another folder (rootDirectory).</summary>
    public static VercelConfig? Load(string folder)
    {
        if (Read(folder) is not { } root) return null;
        if (RootDirectory(root) is { Length: > 0 }) return null;
        return new VercelConfig(Str(root, "installCommand"), Str(root, "buildCommand"), Str(root, "outputDirectory"), Str(root, "framework"));
    }

    /// <summary>The folder that the repo root's vercel.json points at with rootDirectory, like "website".</summary>
    public static string? MainFolder(string repoRoot) => Read(repoRoot) is { } root ? RootDirectory(root) : null;

    internal static JsonElement? Read(string folder)
    {
        var path = Path.Combine(folder, "vercel.json");
        try
        {
            if (!File.Exists(path) || RepoFiles.ReadBounded(path, 256 * 1024) is not { } text) return null;
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? RootDirectory(JsonElement root) =>
        Str(root, "rootDirectory") is { } dir && NodeScripts.FromPackage("", dir) is { Length: > 0 } normalized ? normalized : null;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
}
