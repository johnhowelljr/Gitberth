using System.Collections;

namespace Gitberth.Agent;

/// <summary>
/// The environment the app and every exec get: the container's own, as the agent was given it, without the agent's own
/// variables (GITBERTH_AGENT_*: its key above all, which no other process ever sees), then an exec's own variables over
/// it, then what Docker adds when it's missing: PATH, HOME (the user's), and TERM for a terminal.
/// </summary>
internal static class ChildEnv
{
    /// <summary>The prefix of the variables only the agent uses: they never reach the app or an exec.</summary>
    public const string AgentPrefix = "GITBERTH_AGENT_";

    /// <summary>The container's environment as this process got it, the agent's own variables left out, by name.</summary>
    public static SortedDictionary<string, string> Container()
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string key && e.Value is string value) all[key] = value;
        return Without(all);
    }

    /// <summary>The variables without the agent's own.</summary>
    public static SortedDictionary<string, string> Without(IDictionary<string, string> variables)
    {
        var kept = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in variables)
            if (!key.StartsWith(AgentPrefix, StringComparison.Ordinal)) kept[key] = value;
        return kept;
    }

    /// <summary>
    /// A process's environment as KEY=VALUE lines: <paramref name="container"/>'s, <paramref name="extra"/> (an exec's
    /// KEY=VALUE entries; one without = is left out, as is one of the agent's own) over it, then PATH, HOME and (with a
    /// terminal) TERM where they're missing.
    /// </summary>
    public static List<string> For(IReadOnlyDictionary<string, string> container, IEnumerable<string>? extra, UserIds? user, bool tty)
    {
        var env = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in container)
            if (!key.StartsWith(AgentPrefix, StringComparison.Ordinal)) env[key] = value;
        // Docker's own for a terminal, which the exec's variables may change.
        if (tty && !env.ContainsKey("TERM")) env["TERM"] = "xterm";
        foreach (var entry in extra ?? [])
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0) continue;
            var key = entry[..eq];
            if (!key.StartsWith(AgentPrefix, StringComparison.Ordinal)) env[key] = entry[(eq + 1)..];
        }
        if (!env.ContainsKey("PATH")) env["PATH"] = Spawn.DefaultPath;
        if (!env.ContainsKey("HOME")) env["HOME"] = user?.Home ?? "/root";
        return [.. env.Select(kv => $"{kv.Key}={kv.Value}")];
    }

    /// <summary>A variable's value in KEY=VALUE lines; null when it isn't there.</summary>
    public static string? Value(IEnumerable<string> env, string name)
    {
        string? found = null;
        foreach (var entry in env)
            if (entry.Length > name.Length && entry[name.Length] == '=' && entry.StartsWith(name, StringComparison.Ordinal)) found = entry[(name.Length + 1)..];
        return found;
    }
}
