using Gitberth.Apps;
using Gitberth.Network;
using Gitberth.Notes;
using Gitberth.Services;

namespace Gitberth.Components.Apps;

/// <summary>
/// One thing needed to sign in to an app, as its Notes tab and its Overview's card show it: where it's opened, a detail
/// kept in its notes, or one of its variables. Its text form never holds the value.
/// </summary>
/// <param name="Id">Its own within the list: which hidden values are shown is kept by it.</param>
/// <param name="From">Where it comes from: "From its output, 3 days ago".</param>
public sealed record SignInRow(string Id, string Label, string Value, bool Secret, string From)
{
    /// <summary>It's an address of the app's.</summary>
    public Address? Address { get; init; }

    /// <summary>It's kept in the app's notes, which is where it's changed or deleted.</summary>
    public NoteDetail? Detail { get; init; }

    /// <summary>It's one of the app's variables, which is changed on its Environment tab.</summary>
    public bool Variable { get; init; }

    public override string ToString() => $"SignInRow {{ Id = {Id}, Secret = {Secret} }}";

    /// <summary>Everything the Notes tab lists: where the app is opened, what its notes keep, then its variables for signing in.</summary>
    public static IReadOnlyList<SignInRow> Of(AppView view, SettingsView? settings, AppNotes? notes) => [.. Addresses(view), .. Kept(notes), .. Variables(settings)];

    /// <summary>What its notes keep, and its variables for signing in.</summary>
    public static IReadOnlyList<SignInRow> Of(SettingsView? settings, AppNotes? notes) => [.. Kept(notes), .. Variables(settings)];

    // Where a person opens it: its domains first. Inside Docker's networks nobody signs in; a database has no web address,
    // so its address there is the one a client takes.
    private static IEnumerable<SignInRow> Addresses(AppView view)
    {
        var all = (view.AppAddresses?.Addresses ?? view.Addresses?.Addresses ?? [])
            .Where(a => a.Kind is AddressKind.Domain or AddressKind.Lan or AddressKind.OwnLan)
            .OrderBy(a => a.Kind == AddressKind.Domain ? 0 : 1).DistinctBy(a => a.Text).ToList();
        var web = all.Where(a => a.Href is not null).ToList();
        foreach (var a in web.Count > 0 ? web : all)
            yield return new($"address:{a.Text}", "Address", a.Text, Secret: false, a.Kind == AddressKind.Domain ? "Its domain" : "On your network") { Address = a };
    }

    private static IEnumerable<SignInRow> Kept(AppNotes? notes) =>
        (notes?.Details ?? []).Select(d => new SignInRow($"detail:{d.Id}", d.Label, d.Value, d.Secret, FromOf(d)) { Detail = d });

    private static IEnumerable<SignInRow> Variables(SettingsView? settings) => settings is null ? []
        : SignInVariables.Of(settings.Container.Env, settings.App.Image).Select(v => new SignInRow($"variable:{v.Key}", v.Key, v.Value, v.Secret, "Its variable") { Variable = true });

    // "From its output, 3 days ago", "From worker's output, 3 days ago", "Added by alice, 3 days ago", "Saved by the token claude, 3 days ago".
    private static string FromOf(NoteDetail d) => d.Source switch
    {
        NoteSource.Output => d.Service is { } service ? $"From {service}'s output" : "From its output",
        NoteSource.Agent => d.By is { } token ? $"Saved by the token {token}" : "Saved by an agent",
        _ => d.By is { } person ? $"Added by {person}" : "Added by hand",
    } + $", {Format.Ago(d.At)}";
}
