using Gitberth.Detection;

namespace Gitberth.Deploy;

/// <summary>vercel.json's routing, for an image whose app serves itself (a Node server, a Dockerfile, Railpack…).</summary>
public sealed partial class DeployPipeline
{
    /// <summary>
    /// The routes label (<see cref="Docker.ImageLabels.Routes"/>) for an image whose app serves itself, with what the deploy
    /// log says: what the rules are, that they apply on the app's domains through Gitberth's edge (its LAN port is the app
    /// itself), and each rule that can't be done. Null when the app's vercel.json has no routing Gitberth can apply.
    /// </summary>
    internal static string? RoutesLabel(string srcDir, string appDir, DeployLog log)
    {
        var (json, file) = VercelRouting.ReadFor(srcDir, appDir);
        if (json is null) return null;
        var rules = VercelRouting.Parse(json);
        if (rules.Any)
            log.Step($"Routing from {file}: {rules.Summary}. It applies on the app's domains, through Gitberth's edge. The LAN port is the app itself.");
        foreach (var skipped in rules.Skipped) log.Line(skipped);
        if (!rules.Any) return null;
        if (rules.CleanUrls)
            log.Line("Skipped: cleanUrls serving /page from page.html: the app's own server answers its addresses. Gitberth's edge still redirects /page.html to /page.");
        if (json.Length > VercelRouting.MaxLabelChars)
        {
            log.Line($"Skipped: {file}'s routing: it's longer than {VercelRouting.MaxLabelChars / 1024} KB, more than an image's label can carry.");
            return null;
        }
        return json;
    }
}
