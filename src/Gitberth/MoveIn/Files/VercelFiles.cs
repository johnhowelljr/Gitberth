using System.Text.Json;
using Gitberth.Detection;
using Gitberth.MoveIn.Hosts;

namespace Gitberth.MoveIn.Files;

/// <summary>
/// A repo's vercel.json, in Move in's model: one app, in the folder its rootDirectory names, a site for a framework that
/// only builds files and a web app for any other. Everything else in it (its build fields, redirects, rewrites, headers
/// and cron jobs) Gitberth reads at every deploy, as it always has, so nothing of that is copied: notes say what's there.
/// Pure: the file's text in, <see cref="HostFiles"/> out.
/// </summary>
public static class VercelFiles
{
    /// <summary>What a repo's vercel.json says, for an app called <paramref name="name"/>; nothing when it isn't JSON Gitberth can read (with a note).</summary>
    public static HostFiles Read(string name, string? vercelJson)
    {
        var files = new HostFiles();
        if (string.IsNullOrWhiteSpace(vercelJson)) return files;
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(vercelJson, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            files.Notes.Add(new(NoteKind.Cant, "vercel.json isn't JSON Gitberth can read, so nothing in it comes over."));
            return files;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            files.Notes.Add(new(NoteKind.Cant, "vercel.json isn't a JSON object Gitberth can read, so nothing in it comes over."));
            return files;
        }

        var framework = root.Text("framework");
        var notes = new List<MoveNote>
        {
            new(NoteKind.Info, "Gitberth reads vercel.json at every deploy: its install and build commands, output folder, redirects, rewrites and headers apply here as they did on Vercel."),
        };
        if (root.TryGetProperty("crons", out var crons) && crons.ValueKind == JsonValueKind.Array && crons.GetArrayLength() > 0)
            notes.Add(new(NoteKind.Info, $"Its {(crons.GetArrayLength() == 1 ? "cron job runs" : $"{crons.GetArrayLength()} cron jobs run")} here too: Gitberth calls {(crons.GetArrayLength() == 1 ? "its path" : "their paths")} on schedule, as Vercel did."));
        if (root.TryGetProperty("functions", out var functions) && functions.ValueKind == JsonValueKind.Object && functions.EnumerateObject().Any())
            notes.Add(new(NoteKind.Info, "vercel.json's functions settings (memory, duration, regions) are Vercel's own: here the app runs as one container."));
        files.Services.Add(new MoveService
        {
            Key = name,
            Name = name,
            Role = VercelSource.IsStaticFramework(framework) ? ServiceRole.Static : ServiceRole.Web,
            // Gitberth's own key for an app in a folder, which its deploys read too (VercelConfig.RootDirectory).
            Code = new MoveCode(null, Folder: VercelConfig.RootDirectory(root)),
            Notes = notes,
        });
        return files;
    }
}
