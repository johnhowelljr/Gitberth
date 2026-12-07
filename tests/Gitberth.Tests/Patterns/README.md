# The regular expressions' own tests

Every regular expression of Gitberth's is a `[GeneratedRegex]` member, and each has a table of cases here: texts it
must match (with the groups it captures), everything it must find in a text, and the near-misses it must reject. A
test of the code that calls a pattern shows that the code works for the inputs that test happens to give; the table
shows what the pattern itself does, part by part, including the inputs no caller's test thought of.

`PatternTests` holds it together:

- **Every_regular_expression_has_cases_of_its_own** fails while a pattern has no table, and lists each, with the
  fingerprint to pin it to. The patterns that came before the tables are on `StillToWrite.txt`, each with the
  fingerprint it had when it was listed: those may go without a table until they change. The list only shrinks:
  nothing new goes on it, a listed pattern that changes needs its table first, and once a listed pattern has its table
  the test asks for its line to come off.
- **Every_table_is_for_a_pattern_as_it_is_now** fails when a pattern changed since its cases were written (its
  fingerprint isn't the pinned one), when a table names a member that's gone, or when a table has nothing it must
  match or nothing it must reject.
- **Each_regular_expression_does_what_its_cases_say** runs one pattern's cases (one result per pattern). A case that
  takes over 5 seconds fails too: the pattern backtracks without end on that text.

A pattern Gitberth builds at run time (from a glob, a rule, a search the user typed, or around a name read from the
app's own code with `Regex.Escape`) isn't a fixed pattern and has no table: the tests of the code that builds it cover
it. Any fixed pattern is a `[GeneratedRegex]` member, never an inline `Regex.Match(text, "...")`
(`Fixed_patterns_are_generated` fails on one, and lists it): only then can it have a table and coverage of its own.
A pattern in a `.razor` component goes in its code-behind (`Health.razor.cs`): the generator can't see into `.razor`
files.

## A table

One class per source file, in the same folders: the cases for `src/Gitberth/Git/GitHubRepoRef.cs` are
`Patterns/Git/GitHubRepoRefPatterns.cs`. It implements `IPatternTable`, and its `Cases` has one `PatternCase` per
pattern of that file:

```csharp
public sealed class GitHubRepoRefPatterns : IPatternTable
{
    private const string Type = "Gitberth.Git.GitHubRepoRef";

    public static IEnumerable<PatternCase> Cases =>
    [
        // GitHub's rule for a user or organization name: letters, digits and dashes, not starting with a dash, 39 at most.
        PatternCase.For(Type, "OwnerName", "6c6c64df")
            .Matches("octo-cat")
            .Matches("o" + new string('a', 38))
            .Rejects("-octo")
            .Rejects("o" + new string('a', 39))
            .Rejects("octo\n"),
    ];
}
```

- `PatternCase.For(type, member, fingerprint)`: the type's full name (a nested type's with a `+`:
  `Gitberth.Detection.Outer+Inner`), the member's name, and its fingerprint, which the first guard test prints.
- `.Matches(text, (group, value), ...)`: the first match succeeds, and each group named captured that value. A group
  by name or number (`"0"` is the whole match); `null` for a group that took no part.
- `.FindsAll(text, values...)`: every match in the text, in order, by value. `FindsAll(text)` with no values: none.
- `.Rejects(text)`: nothing in the text matches.

A table needs at least one thing the pattern must match and one it must reject.

## What a good table has

- **Real inputs**, from where the pattern is used: the line of a Dockerfile, a `package.json`, a `docker ps` status, a
  URL as people paste it. A pattern with `Multiline` gets whole files, several lines.
- **Every capture group's value**, on more than one input.
- **Every part taken and not taken**: each alternative; each optional part present and absent; each repetition at its
  least, at its most and one past it.
- **Near-misses**: one character off (case, a missing or extra separator, a prefix or suffix glued on), the right
  words in the wrong place, `$` with a final newline (`$` matches before one; `\z` doesn't), an empty string.
- **Late failures**: texts that match most of the way and fail near the end, so the pattern backtracks.

## Is it covered?

Each pattern's own code (what .NET generates for it) shows which of its parts the cases took. Run the pattern tests
alone with coverage, then `tests/coverage/regexcov.py` on the result:

```sh
dotnet build src/Gitberth -c Release --no-incremental -p:EmitCompilerGeneratedFiles=true
dotnet test tests/Gitberth.Tests -c Release --filter "FullyQualifiedName~Gitberth.Tests.Patterns" \
  --collect "XPlat Code Coverage" --results-directory /tmp/pc -p:EmitCompilerGeneratedFiles=true
python3 tests/coverage/regexcov.py \
  src/Gitberth/obj/Release/net10.0/generated/System.Text.RegularExpressions.Generator/System.Text.RegularExpressions.Generator.RegexGenerator/RegexGenerator.g.cs \
  /tmp/pc --only GitHubRepoRef
```

regexcov lists each pattern's lines and branches, and the parts no case took, named as the generator names them
("1st capture group > Match with 2 alternative expressions > Branch 1 > Match the string "web"."). The regression's
report has the same, for everything the whole run did, and the stats page the totals. The first line writes the
generator's code out afresh: a build that doesn't compile again leaves an older copy, which doesn't fit the
coverage (regexcov says so).

Some of the generator's code can't be reached by any input, and isn't counted: a timeout check (Gitberth sets no
default timeout); the match's check of its start in a pattern anchored at the start (`^`, `\A`), which is only ever
tried at position 0; an optional part's jump back for a second pass; and the match's first check of what the search
already found (the string the pattern begins with, or a character of the set it begins with). Any other part no input
can reach gets a comment at the pattern's cases, `// Not reached: <the part, as the report names it>: <why>`.

## When a pattern changes

The pin test fails: read the cases against the new pattern, change what changed, add cases for what's new, and pin
them to the fingerprint it prints. A pattern on `StillToWrite.txt` that changes has no cases to read yet: write its
table, and take its line off the list. When a case shows the pattern is wrong (it matches what it shouldn't), fix the
pattern, add a test of the code that calls it, and pin the table to the fixed pattern.
