using System.Text.Json.Nodes;
using Gitberth.Detection;

namespace Gitberth.MoveIn.Files;

/// <summary>
/// A Render static site's redirect and rewrite rules and its response headers (its dashboard's, through the API, or
/// render.yaml's routes and headers) as vercel.json's own routing, what BuildSettings.Routing holds and VercelRouting reads.
/// It's one list of vercel.json's routes: the headers first (they go on every answer that matches, and the routing goes
/// on), then, after {"handle": "filesystem"}, the rules in Render's order (priority, lowest first, then as listed), so a
/// file at the address is served before any rule, as on Render (a single-page app's /* → /index.html rewrite leaves its
/// assets alone) and the first rule that matches wins. A redirect is a 301, as Render's are; a rewrite to an address outside
/// (https://…) is proxied. A * at the end of a source is the rest of the path and :name a segment, both used in the
/// destination as Render writes them (* and :name); a trailing slash matches either way. What can't be done here is left
/// out with a Cant note (never naming the destination: a proxy's may carry a key). Pure.
/// </summary>
public static class RenderRouting
{
    /// <summary>A rule: its type (redirect or rewrite), source path and destination, and its place in Render's order (priority, lowest first).</summary>
    public sealed record Rule(string Type, string Source, string Destination, int Priority = 0);

    /// <summary>A response header Render sets on the paths <paramref name="Path"/> matches (/*, /assets/*).</summary>
    public sealed record Header(string Path, string Name, string Value);

    /// <summary>The rules and headers as vercel.json's routes (no JSON when nothing comes over), how many routes, and notes on what doesn't.</summary>
    public static NetlifyRouting.Result Convert(IReadOnlyList<Rule> rules, IReadOnlyList<Header> headers)
    {
        var notes = new List<MoveNote>();
        var routes = new JsonArray();
        var count = 0;

        // The headers: one route per path, in the order the paths first come.
        foreach (var group in headers.Where(h => h.Path.Trim().Length > 0).GroupBy(h => h.Path.Trim(), StringComparer.Ordinal))
        {
            var path = group.Key;
            if (!path.StartsWith('/'))
            {
                notes.Add(Cant($"The headers for {path} don't come over: Gitberth sets headers by path (/…)."));
                continue;
            }
            // A name given twice is one header, its values joined with commas.
            var merged = new List<(string Name, string Value)>();
            foreach (var h in group)
            {
                var (name, value) = (h.Name.Trim(), h.Value.Trim());
                if (name.Length == 0) continue;
                if (VercelRouting.HeaderProblem(name, value) is { } problem)
                {
                    notes.Add(Cant($"The header {name} for {path} doesn't come over: {problem}"));
                    continue;
                }
                var at = merged.FindIndex(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) merged[at] = (merged[at].Name, merged[at].Value + ", " + value);
                else merged.Add((name, value));
            }
            if (merged.Count == 0) continue;
            var values = new JsonObject();
            foreach (var (name, value) in merged) values[name] = value;
            var route = new JsonObject { ["src"] = NetlifyRouting.HeaderPathRegex(path), ["headers"] = values, ["continue"] = true };
            if (NetlifyRouting.Problem(route, afterFiles: false) is { } why)
            {
                notes.Add(Cant($"The headers for {path} don't come over: {why}"));
                continue;
            }
            routes.Add(route);
            count++;
        }

        // The rules, after the files.
        var after = rules.Select((rule, n) => (Rule: rule, N: n)).OrderBy(r => r.Rule.Priority).ThenBy(r => r.N)
            .Select(r => Route(r.Rule, notes)).OfType<JsonObject>().ToList();
        if (after.Count > 0)
        {
            routes.Add(new JsonObject { ["handle"] = "filesystem" });
            foreach (var route in after) routes.Add(route);
            count += after.Count;
        }
        return new NetlifyRouting.Result(count == 0 ? null : new JsonObject { ["routes"] = routes }.ToJsonString(), count, notes);
    }

    // One rule as a route; null, with a note, when it can't come over.
    private static JsonObject? Route(Rule rule, List<MoveNote> notes)
    {
        var type = rule.Type.Trim().ToLowerInvariant();
        var source = rule.Source.Trim();
        var destination = rule.Destination.Trim();
        if (type is not ("redirect" or "rewrite"))
        {
            notes.Add(Cant($"Render's rule for {source} ({rule.Type}) doesn't come over: Gitberth knows redirects and rewrites."));
            return null;
        }
        var what = $"The {type} from {source}";
        if (!source.StartsWith('/'))
        {
            notes.Add(Cant($"{what} doesn't come over: its source isn't a path (/…)."));
            return null;
        }
        if (!(destination.StartsWith('/') || destination.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || destination.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            notes.Add(Cant($"{what} doesn't come over: its destination isn't a path (/…) or an address (https://…)."));
            return null;
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (NetlifyRouting.PathRegex(source, names) is not { } regex)
        {
            notes.Add(Cant($"{what} doesn't come over: Gitberth takes a * only at the end of a path."));
            return null;
        }
        // The source's * is the destination's *; its :name the destination's :name.
        var dest = NetlifyRouting.Destination(names.Contains("splat") ? destination.Replace("*", ":splat", StringComparison.Ordinal) : destination, names);
        var route = new JsonObject { ["src"] = regex };
        if (type == "redirect")
        {
            route["status"] = 301;
            route["headers"] = new JsonObject { ["Location"] = dest };
        }
        else route["dest"] = dest;
        if (NetlifyRouting.Problem(route, afterFiles: true) is { } problem)
        {
            notes.Add(Cant($"{what} doesn't come over: {problem}"));
            return null;
        }
        return route;
    }

    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
