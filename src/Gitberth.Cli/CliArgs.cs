namespace Gitberth.Cli;

/// <summary>One option a command takes: its long name, a short one, and whether a value follows it.</summary>
public sealed record OptionSpec(string Name, char? Short = null, bool TakesValue = false);

/// <summary>
/// A command's words after its name: the plain ones in order, and its options. <c>--name value</c>, <c>--name=value</c>
/// and <c>-n value</c> all work; <c>--</c> ends the options. An option the command doesn't take, one given twice, or one
/// without its value is a usage error, said in a sentence.
/// </summary>
public sealed class CliArgs
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Positionals { get; }

    private CliArgs(List<string> positionals, Dictionary<string, string?> options)
    {
        Positionals = positionals;
        _options = options;
    }

    /// <summary>Whether a switch (or an option with a value) was given.</summary>
    public bool Has(string name) => _options.ContainsKey(name);

    /// <summary>An option's value, or null when it wasn't given.</summary>
    public string? Value(string name) => _options.TryGetValue(name, out var v) ? v : null;

    /// <summary>The n-th plain word, or null.</summary>
    public string? At(int index) => index < Positionals.Count ? Positionals[index] : null;

    public static CliArgs Parse(string command, IReadOnlyList<string> words, IReadOnlyList<OptionSpec> specs, int maxPositionals)
    {
        var positionals = new List<string>();
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        var onlyPlain = false;
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (onlyPlain || word == "-" || !word.StartsWith('-'))
            {
                positionals.Add(word);
                continue;
            }
            if (word == "--")
            {
                onlyPlain = true;
                continue;
            }
            string name;
            string? inline = null;
            OptionSpec? spec;
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                var body = word[2..];
                var eq = body.IndexOf('=');
                if (eq >= 0) (body, inline) = (body[..eq], body[(eq + 1)..]);
                name = body;
                spec = specs.FirstOrDefault(s => s.Name == body);
            }
            else
            {
                if (word.Length != 2) throw CliException.Usage($"{word} isn't an option of gitberth {command}: give short options one at a time, like -f.");
                name = word;
                spec = specs.FirstOrDefault(s => s.Short == word[1]);
            }
            if (spec is null) throw CliException.Usage($"gitberth {command} has no option {word.Split('=')[0]}. See gitberth {command} --help.");
            if (options.ContainsKey(spec.Name)) throw CliException.Usage($"--{spec.Name} is given twice: give it once.");
            if (spec.TakesValue)
            {
                if (inline is null)
                {
                    if (i + 1 >= words.Count) throw CliException.Usage($"--{spec.Name} needs a value after it.");
                    inline = words[++i];
                }
                options[spec.Name] = inline;
            }
            else
            {
                if (inline is not null) throw CliException.Usage($"--{spec.Name} takes no value.");
                options[spec.Name] = null;
            }
        }
        if (positionals.Count > maxPositionals)
            throw CliException.Usage($"gitberth {command} doesn't take {positionals[maxPositionals]} here. See gitberth {command} --help.");
        return new CliArgs(positionals, options);
    }
}
