namespace Gitberth.Components.Apps;

/// <summary>
/// An app's notes while somebody writes them. The app's page keeps it, not the Notes tab, so looking something up on another
/// tab loses nothing.
/// </summary>
public sealed class NotesDraft
{
    /// <summary>The text the edit began from; null while nobody edits.</summary>
    public string? Before { get; private set; }

    public string Text { get; set; } = "";

    public bool Editing => Before is not null;

    public bool Unsaved => Before is { } before && before != Text;

    public void Begin(string text) => (Before, Text) = (text, text);

    public void End() => (Before, Text) = (null, "");
}
