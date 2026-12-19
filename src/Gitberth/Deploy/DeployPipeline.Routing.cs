using Gitberth.Detection;

namespace Gitberth.Deploy;

/// <summary>The repo's routing (vercel.json's, or Netlify's files'), for an image whose app serves itself (a Node server, a Dockerfile, Railpack…).</summary>
public sealed partial class DeployPipeline
{
    /// <summary>
    /// The routes label (<see cref="Docker.ImageLabels.Routes"/>) for an image whose app serves itself, with what the deploy
    /// log says: what the rules are, that they apply on the app's domains through Gitberth's edge (its LAN port is the app
    /// itself), and each rule that can't be done. Null when the app's repo (its vercel.json, else Netlify's files:
    /// <see cref="HostRouting"/>) and its build settings have no routing Gitberth can apply.
    /// </summary>
    /// <param name="settingsRouting">The routing in the app's build settings, used when its repo has none.</param>
    /// <param name="output">The output folder in the app's build settings, where its _redirects may be.</param>
    internal static string? RoutesLabel(string srcDir, string appDir, DeployLog log, string? settingsRouting = null, string? output = null)
    {
        var found = HostRouting.For(srcDir, appDir, settingsRouting, output);
        foreach (var note in found.Notes) log.Line(note);
        if (found.Json is not { } json) return null;
        var rules = VercelRouting.Parse(json);
        if (rules.Any)
            log.Step($"Routing from {found.File}: {rules.Summary}. It applies on the app's domains, through Gitberth's edge. The LAN port is the app itself.");
        foreach (var skipped in rules.Skipped) log.Line(skipped);
        if (!rules.Any) return null;
        if (json.Length > VercelRouting.MaxLabelChars)
        {
            log.Line($"Skipped: {HostRouting.RoutingOf(found.File!)}: it's longer than {VercelRouting.MaxLabelChars / 1024} KB, more than an image's label can carry.");
            return null;
        }
        return json;
    }
}
