namespace Gitberth.Tests.Patterns.Detection;

/// <summary>The patterns of src/Gitberth/Detection/Functions.cs: a site's api/ functions, their addresses and their maxDuration.</summary>
public sealed class FunctionsPatterns : IPatternTable
{
    private const string Type = "Gitberth.Detection.ApiFunctions";

    public static IEnumerable<PatternCase> Cases =>
    [
        // The maxDuration in a function's own config object, a number of seconds; the object can't close before it.
        PatternCase.For(Type, "ConfigMaxDuration", "5353b661")
            .Matches("export const config = { maxDuration: 30 };", ("s", "30"))
            .Matches("export const config: Config = {\n  runtime: 'nodejs',\n  maxDuration: 12.5,\n};", ("s", "12.5"))
            .Matches("export  const  config={maxDuration:60}", ("s", "60"))
            .Rejects("export const config = { runtime: 'edge' };")
            .Rejects("const config = { maxDuration: 30 };")
            .Rejects("export const configs = { maxDuration: 30 };")
            .Rejects("export const config = { maxDurationMs: 30 };")
            .Rejects("export const config = { maxDuration: 'thirty' };")
            .Rejects("export const config = { runtime: 'edge' }; const other = { maxDuration: 30 };")
            .Rejects(""),

        // Next.js's way, which Vercel reads for its functions too: maxDuration exported on its own.
        PatternCase.For(Type, "ExportedMaxDuration", "587d172f")
            .Matches("export const maxDuration = 45;", ("s", "45"))
            .Matches("export const maxDuration: number = 5.5", ("s", "5.5"))
            .Matches("export\tconst maxDuration=300", ("s", "300"))
            .Rejects("export const maxDurationSeconds = 5;")
            .Rejects("export let maxDuration = 5;")
            .Rejects("export const maxDuration = process.env.MAX;")
            .Rejects("const maxDuration = 5;"),

        // A part of an address in a file or folder name: [id], [...slug] (a catch-all), [[...slug]] (an optional one).
        PatternCase.For(Type, "Param", "685dd16b")
            .Matches("[id]", ("open", "["), ("dots", null), ("name", "id"), ("close", "]"))
            .Matches("[...slug]", ("open", "["), ("dots", "..."), ("name", "slug"), ("close", "]"))
            .Matches("[[...all]]", ("open", "[["), ("dots", "..."), ("name", "all"), ("close", "]]"))
            .Matches("[[id]]", ("open", "[["), ("dots", null), ("name", "id"), ("close", "]]"))
            .Matches("[_team1]", ("name", "_team1"))
            .Rejects("id")
            .Rejects("[1id]")
            .Rejects("[id")
            .Rejects("id]")
            .Rejects("[...]")
            .Rejects("[[[id]]]")
            .Rejects("[id]x")
            .Rejects("[my-id]")
            .Rejects("[..slug]")
            .Rejects(""),

        // The parts of a route in Vercel's words (/api/users/:id, /api/:slug+), so two files for one address are told.
        PatternCase.For(Type, "ParamName", "02a73201")
            .FindsAll("/api/users/:id/files/:path+", ":id", ":path")
            .FindsAll("/api/:all*", ":all")
            .Matches(":_x9", ("0", ":_x9"))
            .Rejects("/api/users/42")
            .Rejects(":1abc")
            .Rejects("::"),

        // A name that goes into an address as it is, and into nginx's config and a shell's quotes.
        PatternCase.For(Type, "Plain", "5846a855")
            .Matches("hello")
            .Matches("v1.2")
            .Matches("a_b-c~d@e+f")
            .Rejects("")
            .Rejects("bad name")
            .Rejects("a/b")
            .Rejects("[id]")
            .Rejects("naïve")
            .Rejects("a$b")
            .Rejects("it's"),
    ];
}
