namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Apps/BuildSettingsRules.cs: the Build and start card's Process and Framework fields.</summary>
public sealed class BuildSettingsRulesPatterns : IPatternTable
{
    private const string Type = "Gitberth.Apps.BuildSettingsRules";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A Procfile's process name: letters, digits, - and _, nothing else, the whole of the field.
        PatternCase.For(Type, "ProcessName", "6151908a")
            .Matches("web")
            .Matches("worker")
            .Matches("release_2")
            .Matches("clock-tick")
            .Matches("W")
            .Rejects("")
            .Rejects("web worker")
            .Rejects("web:")
            .Rejects("worker\n")
            .Rejects("ünïcode")
            .Rejects("web;rm"),

        // A framework in Vercel's names: starts with a letter or digit, then letters, digits, dots and dashes.
        PatternCase.For(Type, "FrameworkName", "665c42b4")
            .Matches("nextjs")
            .Matches("create-react-app")
            .Matches("sveltekit-1")
            .Matches("Astro")
            .Matches("hugo.0")
            .Rejects("")
            .Rejects("-vite")
            .Rejects(".vite")
            .Rejects("next js")
            .Rejects("nextjs\n")
            .Rejects("vite/react"),
    ];
}
