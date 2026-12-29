using System.ComponentModel;
using Gitberth.Data;
using Gitberth.Notes;
using ModelContextProtocol.Server;

namespace Gitberth.Agents.Tools;

/// <summary>A sign-in detail for save_app_notes. Its text form never holds the value.</summary>
public sealed record NoteDetailInput(
    [property: Description("What it is, as its owner reads it: Sign-in key, User name, Password. One the notes have under that name already gets this value.")] string Name,
    [property: Description("Its value.")] string Value,
    [property: Description("Show it as dots until somebody asks for it (default true). false for what's no secret, like a user name.")] bool? Hidden = null)
{
    public override string ToString() => $"NoteDetailInput {{ Name = {Name}, Hidden = {Hidden} }}";
}

/// <summary>
/// An app's Notes tab, as an agent fills it: what it made while it set the app up would otherwise be only in its chat.
/// There's no tool that reads them back: they hold passwords, which no tool returns.
/// </summary>
[McpServerToolType]
public sealed class NotesTools(AgentContext ctx, NotesService notes)
{
    [McpServerTool(Name = "save_app_notes", Title = "Save an app's notes", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Saves how to sign in to an app, and anything its owner should know about it, on its Notes tab, where they find it later. Use it whenever you make or " +
        "learn a key, a password or a first user while setting an app up: what's only in a chat or a terminal is lost. Its addresses are on the tab by " +
        "themselves. Kept encrypted; no tool reads them back.")]
    public async Task<object> SaveAppNotes(
        [Description("The app: its key, name or number.")] string app,
        [Description("What's needed to sign in, one by one: a key, a user name, a password.")] IReadOnlyList<NoteDetailInput>? details = null,
        [Description("Text for its notes, in Markdown: how to make another key, where its settings are. Added after what's there. No secrets in it: they go in details.")] string? text = null,
        [Description("true to put text in the place of what's there instead of after it.")] bool replace_text = false,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        if (details is not { Count: > 0 } && string.IsNullOrWhiteSpace(text)) throw new ToolError("Give details, text or both.");
        var outcome = await notes.SaveAsync(view.Summary.Key, [.. (details ?? []).Select(d => new DetailInput(d.Name, d.Value, d.Hidden ?? true))],
            string.IsNullOrWhiteSpace(text) ? null : text, replace_text, ct);
        if (!outcome.Ok) throw new ToolError(outcome.Message);
        return new { app = view.Summary.Title, message = outcome.Message, page = $"{await ctx.RootAsync(ct)}{view.Summary.Href}/notes" };
    }
}
