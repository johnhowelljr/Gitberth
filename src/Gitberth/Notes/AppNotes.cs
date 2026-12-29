using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gitberth.Notes;

/// <summary>Who put a sign-in detail in an app's notes. Kept by name: only ever added.</summary>
public enum NoteSource
{
    /// <summary>Somebody signed in to Gitberth.</summary>
    Person,

    /// <summary>Gitberth, from what the app printed when it started (<see cref="SignInReader"/>).</summary>
    Output,

    /// <summary>An AI agent or a script, with an API token.</summary>
    Agent,
}

/// <summary>One thing needed to sign in to an app or to use it: a user name, a password, a key. Its text form never holds the value.</summary>
/// <param name="Id">Its own ID within the app's notes.</param>
/// <param name="Label">What it is: Password, Sign-in key.</param>
/// <param name="Secret">Hidden until it's asked for.</param>
/// <param name="At">When its value was saved.</param>
public sealed record NoteDetail(string Id, string Label, string Value, bool Secret, NoteSource Source, DateTime At)
{
    /// <summary>The person, or the API token, that saved it; null for the app's own output.</summary>
    public string? By { get; init; }

    /// <summary>The Compose service that printed it, when it isn't the app's web service.</summary>
    public string? Service { get; init; }

    public override string ToString() => $"NoteDetail {{ Label = {Label}, Secret = {Secret}, Source = {Source} }}";
}

/// <summary>An app's Notes tab as it's kept: what was written about it (Markdown) and its sign-in details.</summary>
public sealed record AppNotes(string Text, IReadOnlyList<NoteDetail> Details)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter() },
    };

    public static readonly AppNotes None = new("", []);

    /// <summary>
    /// The values from the app's output that somebody deleted or changed here (their SHA-256), so the app printing one again
    /// at its next start doesn't bring it back.
    /// </summary>
    public IReadOnlyList<string> Dismissed { get; init; } = [];

    [JsonIgnore]
    public bool Empty => Text.Length == 0 && Details.Count == 0;

    public static string HashOf(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public string Write() => JsonSerializer.Serialize(this, Json);

    /// <summary>The notes as they were written; null when they can't be read.</summary>
    public static AppNotes? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AppNotes>(json, Json) is { } notes
                ? notes with { Text = notes.Text ?? "", Details = notes.Details ?? [], Dismissed = notes.Dismissed ?? [] }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public override string ToString() => $"AppNotes {{ Text = {Text.Length} characters, Details = {Details.Count} }}";
}

/// <summary>A sign-in detail as somebody gives it. Its text form never holds the value.</summary>
public sealed record DetailInput(string Label, string Value, bool Secret = true)
{
    public override string ToString() => $"DetailInput {{ Label = {Label}, Secret = {Secret} }}";
}

/// <summary>What a change to an app's notes did, or why it was refused.</summary>
public sealed record NotesOutcome(bool Ok, string Message);
