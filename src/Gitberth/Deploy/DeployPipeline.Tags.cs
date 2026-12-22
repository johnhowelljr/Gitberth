using System.Collections.Concurrent;
using Gitberth.Data;

namespace Gitberth.Deploy;

/// <summary>
/// The tags a deploy's builds write, put back when the deploy doesn't take over. A build tags its image by its commit
/// (gitberth/&lt;slug&gt;:&lt;sha7&gt;, a Compose app's gitberth/&lt;slug&gt;/&lt;service&gt;:&lt;sha7&gt;), so a build of a commit whose image
/// is still here moves that tag to its new image as it ends: the commit the app runs, built again for a base image's new
/// build, without the build cache, or with other build-time values; or one a rollback goes back to. When the new version
/// then fails its checks, is cancelled or is rolled back, the app still runs the image it ran, but whatever starts from the
/// tag later (a recreate for a settings change, a scheduled restart, a recovery, a rollback, a Compose app's release brought
/// back) would start the one that didn't take over. So each tag a deploy that didn't take over moved names the image it
/// named before again.
/// </summary>
public sealed partial class DeployPipeline
{
    // The tags each running deploy's builds write, by deploy, with the image each named before (its ID on this host).
    private readonly ConcurrentDictionary<int, List<(string Tag, string Was)>> _tagsBefore = new();

    /// <summary>
    /// Notes which image a tag names on this host before a build of the deploy writes it: nothing when it names none yet (a
    /// new commit's), or when it's noted for the deploy already (a build tried again). Never the build's problem: one that
    /// can't be read is left unnoted.
    /// </summary>
    private async Task NoteTagAsync(Deployment dep, string tag)
    {
        string? id;
        try
        {
            id = await _docker.ImageIdAsync(tag, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't read which image {Tag} names before deploy {DeploymentId} builds it", tag, dep.Id);
            return;
        }
        if (id is null) return;
        var noted = _tagsBefore.GetOrAdd(dep.Id, _ => []);
        lock (noted)
            if (!noted.Exists(n => n.Tag == tag)) noted.Add((tag, id));
    }

    /// <summary>
    /// A deploy that didn't take over: each tag its builds moved names the image it named before again, which the log says.
    /// One that can't (that image is gone) is a warning there; it's never the deploy's problem.
    /// </summary>
    private async Task PutTagsBackAsync(Deployment dep, AppDefinition app, DeployLog log)
    {
        if (!_tagsBefore.TryGetValue(dep.Id, out var noted)) return;
        List<(string Tag, string Was)> tags;
        lock (noted) tags = [.. noted];
        foreach (var (tag, was) in tags)
        {
            try
            {
                if (await _docker.ImageIdAsync(tag, CancellationToken.None) == was) continue;
                var tagged = await _docker.TagAsync(was, tag, CancellationToken.None);
                log.Line(!tagged.Ok ? TagNotBack(tag, LastLine(tagged.ErrorText))
                    : tag == app.CurrentImage ? $"{tag} names the image the app runs again."
                    : $"{tag} names the image it named before this deploy again.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't put {Tag} back on its image after deploy {DeploymentId}", tag, dep.Id);
                log.Line(TagNotBack(tag, ex.Message));
            }
        }
    }

    /// <summary>What the deploy's log says when a tag can't be put back on the image it named before.</summary>
    internal static string TagNotBack(string tag, string why) =>
        $"warning: {tag} still names the image this deploy built, so a settings change or a restart would start that one: the image it named "
        + $"before couldn't be tagged with it again ({why.TrimEnd('.')}).";

    /// <summary>What was noted for a deploy goes once it has ended.</summary>
    private void ForgetTags(Deployment dep) => _tagsBefore.TryRemove(dep.Id, out _);
}
