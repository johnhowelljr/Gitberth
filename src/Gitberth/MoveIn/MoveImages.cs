using Gitberth.Images;
using Gitberth.Sources;

namespace Gitberth.MoveIn;

/// <summary>An app the move made from an image: its ID, name, key and slug, and what its create said.</summary>
public sealed record ImageAppMade(int AppId, string Name, string Key, string Slug, string Message);

/// <summary>
/// Move in's apps of the services a host ran from an image (Railway's image services, Render's image-backed ones): made as
/// New app › Registry image makes one (<see cref="AppCreator.DraftFromServiceAsync"/>, its plan, its create), with the
/// service's variables, port, health path, limits, volumes and where it came from, and created without being started: the
/// move starts it once its databases and their data are there. An image from a registry that wants a sign-in Gitberth
/// doesn't have is refused before anything's made, saying where to add one: a host's registry password is never asked
/// for, read or kept.
/// </summary>
internal sealed class MoveImages(AppCreator creator, ImageService images)
{
    /// <summary>The app made; else a <see cref="GitAppException"/> with why not (nothing was made then).</summary>
    public async Task<ImageAppMade> CreateAsync(ServiceImage service, MovedFrom from, CancellationToken ct)
    {
        if (ImageReference.Parse(service.Image) is not { } reference) throw new GitAppException(ImageService.NotAReference(service.Image));
        // Asked of its registry first: one that wants a sign-in Gitberth has none for would fail its pull later.
        var remote = await images.ResolveAsync(service.Image, null, ct);
        if (remote is { Found: false, Unauthorized: true } && !await images.SignedInAsync(reference, null, ct))
            throw new GitAppException(SignInNeeded(reference));
        var draft = await creator.DraftFromServiceAsync(service, ct) with { MovedFrom = from };
        var plan = await creator.PlanAsync(draft, ct);
        if (!plan.CanCreate)
            throw new GitAppException(plan.Problems.Count > 0 ? string.Join(" ", plan.Problems.Select(p => p.Message.Trim()).Distinct()) : plan.Disk.Problem ?? "There isn't enough free disk space to pull it.");
        var result = await creator.Start(plan).Completion;
        if (!result.Ok || result.AppId is not int appId) throw new GitAppException(result.Message);
        return new ImageAppMade(appId, draft.Name, result.Key ?? plan.Container, plan.Slug, result.Message);
    }

    /// <summary>Why an image whose registry wants a sign-in isn't made, and what to do: the sign-in goes in Gitberth's own Settings.</summary>
    internal static string SignInNeeded(ImageReference reference) =>
        $"{reference.RegistryName} wants a sign-in for {reference.Familiar} (or doesn't have it), and Gitberth has none for it: "
        + "add the registry in Settings › Registries, then New app › Registry image.";
}
