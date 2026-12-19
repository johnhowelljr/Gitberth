namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Databases/PostgresSql.cs: the version psql says it is (psql --version), before a plain SQL dump is loaded.</summary>
public sealed class PostgresSqlPatterns : IPatternTable
{
    private const string Type = "Gitberth.Databases.PostgresSql";

    public static IEnumerable<PatternCase> Cases =>
    [
        // psql --version: "psql (PostgreSQL) 18.1", with a Debian or Alpine build's words after it; 9.6's three numbers; a
        // beta's major alone.
        PatternCase.For(Type, "PsqlVersionText", "63d3a0b0")
            .Matches("psql (PostgreSQL) 18.1 (Debian 18.1-1.pgdg13+2)\n", ("1", "18"), ("2", "1"), ("3", null))
            .Matches("psql (PostgreSQL) 17.5", ("1", "17"), ("2", "5"), ("3", null))
            .Matches("psql (PostgreSQL) 16.10", ("1", "16"), ("2", "10"), ("3", null))
            .Matches("psql (PostgreSQL) 9.6.24", ("1", "9"), ("2", "6"), ("3", "24"))
            .Matches("psql (PostgreSQL) 18beta1", ("1", "18"), ("2", null), ("3", null))
            .Matches("psql (PostgreSQL)  13.22", ("1", "13"), ("2", "22"), ("3", null))
            // Another program's, no version, no space before it, or nothing at all.
            .Rejects("psql 18.1")
            .Rejects("psql (PostgreSQL)18.1")
            .Rejects("psql (PostgreSQL) x")
            .Rejects("psql (postgresql) 18.1")
            .Rejects("sh: psql: not found")
            .Rejects(""),
    ];
}
