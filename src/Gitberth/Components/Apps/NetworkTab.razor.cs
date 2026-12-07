using System.Text.RegularExpressions;

namespace Gitberth.Components.Apps;

// The tab's pattern: generated, so it has its own tests (tests/Gitberth.Tests/Patterns).
public partial class NetworkTab
{
    // Between a lowercase and an uppercase letter: where "PostgresDatabase" gets its space.
    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex CamelHump();
}
