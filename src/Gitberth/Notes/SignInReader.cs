using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gitberth.Diagnosis;

namespace Gitberth.Notes;

/// <summary>A sign-in detail an app printed. Its text form never holds the value.</summary>
public sealed record FoundDetail(string Label, string Value, bool Secret = true)
{
    public override string ToString() => $"FoundDetail {{ Label = {Label}, Secret = {Secret} }}";
}

/// <summary>
/// Finds, line by line, what an app prints about signing in to it when it starts for the first time: the password it made
/// for its admin (qBittorrent's, Jenkins's, MySQL's generated root password), a root token, a setup code, the user name that
/// goes with it, or the file it left the password in. It looks for a sentence that says so and a value at its end that can
/// be one: "Admin password: not set", a masked or hashed one, a database's and a failed sign-in's aren't taken. One reader
/// per start of a container: it remembers the lines just before, where a user name or "the following password:" was said. Pure.
/// </summary>
public sealed partial class SignInReader
{
    public const string UserLabel = "User name", PasswordLabel = "Password", FileLabel = "Password file";

    // How far apart, in lines with something on them, a user name and its password may be, and a password and the line that
    // says it follows.
    private const int UserBefore = 12, UserAfter = 5, ValueAfter = 3;

    // How many characters of a sentence may stand between a password's name and its value.
    private const int Between = 90;

    private (string Name, int Line)? _user;
    private (string Label, int Until)? _awaited;
    private int _wantsUser;
    private int _line;

    /// <summary>What a line says about signing in, the user name first; nothing for nearly every line.</summary>
    public IReadOnlyList<FoundDetail> Read(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        _line++;
        if (_awaited is null && !raw.AsSpan().ContainsAny(Hints)) return [];
        var text = Said(raw);
        if (text.Length == 0) return [];

        // "Please use the following password to proceed to installation:", then the password on a line of its own.
        if (_awaited is { } awaited)
        {
            if (!text.Contains(' ') && LooksMade(text) && !Never(text))
            {
                _awaited = null;
                return WithUser(new(awaited.Label, text), null);
            }
            if (_line >= awaited.Until) _awaited = null;
        }

        // A request somebody made, in an access log: what's in it is theirs.
        if (text.Contains("HTTP/", StringComparison.Ordinal)) return [];

        // What's in brackets is an aside: "(reset with bin/elasticsearch-reset-password)", "(use an empty user name)".
        text = Aside().Replace(text, "").TrimEnd();
        var user = UserIn(text);
        // Another service's, or one that didn't work.
        if (Others().IsMatch(text) && !MadeHere(text))
        {
            _user = null;
            return [];
        }
        if (Both(text) is { } both) return Found(both.User, both.Secret);
        if (SecretIn(text) is { } secret) return WithUser(secret, user);
        if (Follows(text) is { } label) _awaited = (label, _line + ValueAfter);

        if (user is null) return [];
        // Its password was said just before: the user name is the rest of it.
        if (_line <= _wantsUser)
        {
            _wantsUser = 0;
            return [new(UserLabel, user, Secret: false)];
        }
        _user = (user, _line);
        return [];
    }

    // ---- What a line says ----

    // The line's words, without its colors and the frame around it (***, |, =====); a JSON line's message, with its fields
    // that could matter after it as key=value.
    private static string Said(string raw)
    {
        var text = LogText.Plain(raw).Trim();
        if (text.StartsWith('{') && FromJson(text) is { } message) text = message;
        return Frame().Replace(text, "").Trim();
    }

    private static string? FromJson(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var said = new StringBuilder();
            var fields = new StringBuilder();
            foreach (var p in json.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { Length: > 0 } value) continue;
                if (p.Name.ToLowerInvariant() is "msg" or "message" or "log" or "text") said.Append(value.Trim()).Append(' ');
                else if (p.Name.AsSpan().ContainsAny(Hints) && !value.Contains(' ')) fields.Append(p.Name).Append('=').Append(value).Append(' ');
            }
            return said.Append(fields).ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // "Default credentials: admin / admin123".
    private static (FoundDetail User, FoundDetail Secret)? Both(string text)
    {
        if (!Fresh().IsMatch(text) || Pair().Match(text) is not { Success: true } m) return null;
        var (user, value) = (m.Groups["user"].Value, m.Groups["value"].Value.TrimEnd('.'));
        // An address (localhost:3000, example.com/admin) isn't a user name with a password.
        if (IsWord(user) || Never(value) || value.StartsWith('/') || value.All(char.IsAsciiDigit) || user.Contains('.') && !user.Contains('@')) return null;
        return (new(UserLabel, user, Secret: false), new(PasswordLabel, value));
    }

    // A password, a token or the file a password is in, when the line gives it.
    private static FoundDetail? SecretIn(string text)
    {
        if (LinkToken().Match(text) is { Success: true } link) return new("Token", link.Groups["value"].Value);
        var told = SetUp().IsMatch(text);
        foreach (Match word in Password().Matches(text))
            foreach (var value in Values(text, word, told))
            {
                if (value.StartsWith('/'))
                {
                    if (value.StartsWith("/run/secrets/", StringComparison.Ordinal)) continue;
                    return new(FileLabel, value, Secret: false);
                }
                // "Password: k3Xw9q" by itself says enough; in a sentence, something has to say it's for signing in.
                if (told || (LooksMade(value) && Alone(text, word.Index))) return new(LabelOf(text), value);
            }
        foreach (Match key in Key().Matches(text))
            if (ForSignIn(key, text))
                foreach (var value in Values(text, key, told: true))
                    if (!value.StartsWith('/'))
                        return new(LabelOf(key), value);
        return null;
    }

    // What the sentence gives after a name, nearest first: "password was not set. A temporary password is provided for this
    // session: x" gives "provided", which can't be one, then x.
    private static IEnumerable<string> Values(string text, Match name, bool told)
    {
        var from = name.Index + name.Length;
        for (var m = Given().Match(text, from); m.Success && m.Index - from <= Between; m = Given().Match(text, m.Index + 1))
        {
            var how = text[from..m.Index];
            if (how.AsSpan().ContainsAny(':', '=', '$') || About().IsMatch(how)) yield break;
            if (Value(m, text, told) is { } value) yield return value;
        }
    }

    // The value a match gives, when it can be one.
    private static string? Value(Match m, string text, bool told)
    {
        // "Created the admin with password k3Xw9q": nothing but the value itself says it's one.
        if (m.Groups["bare"] is { Success: true } bare)
            return told && bare.Value.TrimEnd('.', ',', ';', ')') is var word && LooksMade(word) && !Never(word) ? word : null;
        var quoted = m.Groups["quoted"];
        var value = quoted.Success ? quoted.Value : m.Groups["value"].Value.TrimEnd('.', ',', ';', ')');
        if (Never(value)) return null;
        if (quoted.Success) return value;
        var ends = string.IsNullOrWhiteSpace(text[(m.Index + m.Length)..]);
        if (value.StartsWith('/')) return value.IndexOf('/', 1) > 0 ? value : null;
        // "Password: changeme" says it, whatever it is. "Your password is weak", "a password to continue" and "Password: the
        // one you chose" only look the same: there it has to look like one.
        var given = m.Groups["by"].Value.TrimEnd().EndsWith(':') || m.Groups["by"].Value.TrimEnd().EndsWith('=');
        return LooksMade(value) || (ends && (given || (Fresh().IsMatch(text) && Known.Contains(value)))) ? value : null;
    }

    // The label of what the next lines give: "Password for the elastic user:".
    private static string? Follows(string text)
    {
        if (!text.EndsWith(':')) return null;
        if (Key().Match(text) is { Success: true } key && ForSignIn(key, text)) return LabelOf(key);
        return Password().IsMatch(text) && SetUp().IsMatch(text) ? LabelOf(text) : null;
    }

    // An API key or an access token is as often one the app was given for another service.
    private static bool ForSignIn(Match m, string text) =>
        m.Groups["kind"].Value.ToLowerInvariant() is not ("api" or "access" or "auth" or "authentication") || Fresh().IsMatch(text);

    private static bool MadeHere(string text) =>
        text.Contains("generated", StringComparison.OrdinalIgnoreCase) || text.Contains("random", StringComparison.OrdinalIgnoreCase);

    // Nothing is said before it on the line but its time and level.
    private static bool Alone(string text, int at) => text.AsSpan(0, at).TrimEnd() is var before && (before.IsEmpty || !char.IsLetterOrDigit(before[^1]));

    private static string LabelOf(string text) =>
        text.Contains("root", StringComparison.OrdinalIgnoreCase) ? "Root password"
        : text.Contains("temporary", StringComparison.OrdinalIgnoreCase) ? "Temporary password"
        : text.Contains("bootstrap", StringComparison.OrdinalIgnoreCase) ? "Bootstrap password"
        : PasswordLabel;

    // "Root token", "Unseal key 2", "API key".
    private static string LabelOf(Match m)
    {
        var kind = m.Groups["kind"].Value.ToLowerInvariant();
        var number = m.Groups["number"] is { Success: true } n ? " " + n.Value : "";
        return $"{(kind == "api" ? "API" : char.ToUpperInvariant(kind[0]) + kind[1..])} {m.Groups["noun"].Value.ToLowerInvariant()}{number}";
    }

    // "Default login: user admin" gives "user", which isn't a name, then admin.
    private static string? UserIn(string text)
    {
        for (var m = User().Match(text); m.Success; m = User().Match(text, m.Groups["name"].Index))
        {
            var name = m.Groups["name"].Value.TrimEnd('.', '-');
            if (name.Length > 1 && !IsWord(name) && !name.All(char.IsAsciiDigit)) return name;
        }
        return null;
    }

    // A password found: the user name of the same line goes with it, or one said a few lines before; else one said just after may.
    private IReadOnlyList<FoundDetail> WithUser(FoundDetail secret, string? user)
    {
        user ??= _user is { } said && _line - said.Line <= UserBefore ? said.Name : null;
        // A user name is shown as it is, so it's never the password itself, whatever the line's words were.
        if (user == secret.Value && LooksMade(user)) user = null;
        if (user is not null) return Found(new(UserLabel, user, Secret: false), secret);
        _wantsUser = _line + UserAfter;
        return [secret];
    }

    private IReadOnlyList<FoundDetail> Found(FoundDetail user, FoundDetail secret)
    {
        (_user, _wantsUser) = (null, 0);
        return [user, secret];
    }

    // ---- What a value may be ----

    // Not a value: a word of the sentence, a hidden one, a placeholder, a hash, a link, the name of a variable.
    private static bool Never(string value) =>
        value.Length is < 4 or > 512 || IsWord(value) || Masked().IsMatch(value) || Hash().IsMatch(value) || InCapitals().IsMatch(value)
        || value.Contains("://", StringComparison.Ordinal);

    // Made by a program rather than a word of the sentence: letters with digits, capitals inside, or a long number.
    private static bool LooksMade(string value) =>
        value.Length >= 6 && ((value.Any(char.IsAsciiDigit) && value.Any(char.IsAsciiLetter))
            || (value.Skip(1).Any(char.IsAsciiLetterUpper) && value.Any(char.IsAsciiLetterLower))
            || (value.Length >= 10 && value.All(char.IsAsciiDigit)));

    private static bool IsWord(string value) => Words.Contains(value);

    // What a line has to have to be looked at further: nearly every line has none of them.
    private static readonly SearchValues<string> Hints = SearchValues.Create(
        ["pass", "pwd", "token", "key", "secret", "code", "user", "login", "log in", "account", "mail", "credential"], StringComparison.OrdinalIgnoreCase);

    // Default passwords, which look like any word.
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
        { "admin", "administrator", "password", "changeme", "secret", "root", "minioadmin", "guest", "public", "demo", "test" };

    // What stands where a value would, and isn't one.
    private static readonly HashSet<string> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "null", "nil", "undefined", "true", "false", "yes", "no", "set", "unset", "not", "empty", "blank", "missing", "required", "optional", "enabled",
        "disabled", "changed", "unchanged", "updated", "reset", "saved", "stored", "created", "generated", "configured", "provided", "given", "present", "protected",
        "encrypted", "hashed", "exists", "ignored", "skipped", "loaded", "loading", "done", "failed", "error", "incorrect", "invalid", "wrong", "rejected",
        "accepted", "expired", "valid", "hidden", "redacted", "masked", "omitted", "n/a", "this", "that", "your", "with", "from", "using", "used", "user", "users",
        "username", "email", "login", "account", "the", "and", "for", "must", "should", "will", "weak", "strong", "insecure", "secure", "authentication", "prompt",
        "stdin", "file", "environment", "variable", "value", "string", "default", "custom", "random", "unknown", "available", "active", "inactive", "ready", "new",
        "current", "same", "first", "is", "are", "was", "uid", "gid", "group", "name", "type", "id", "successfully", "correct", "above", "below", "here",
    };

    // ---- The patterns ----

    // Where a name begins: at a word's start, not in an address or an option, after what a name in one word has before it
    // (RootPass, ROOT_PASSWORD).
    private const string Named = @"(?<![?&/.\-\w])(?:[A-Za-z0-9]*[a-z](?=[A-Z])|\w*_)?";

    // Where a word of a sentence or of a name begins and ends: "root" is in "root password", ROOT_PASSWORD and RootPass, not in "uprooted".
    private const string Begins = @"(?<![a-z](?=[a-z])|[A-Z](?=[A-Z]))", Ends = @"(?![a-z])";

    // A frame around a line: "***    Password: x    ***", "| Password: x |".
    [GeneratedRegex(@"^[\s*|│┃║#=>+-]+(?=\s)|\s+[*|│┃║#=+-]+$")]
    private static partial Regex Frame();

    // Words in brackets.
    [GeneratedRegex(@"\s?\([^()]*\)")]
    private static partial Regex Aside();

    // A password's name: "password", "passphrase", "RootPass", "ADMIN_PASSWORD".
    [GeneratedRegex(Named + @"(?i:pass(?:word|phrase|code|wd)?|pwd)(?![A-Za-z])")]
    private static partial Regex Password();

    // A key's: "Root Token", "Unseal Key 1", "Super user authentication token"; not an option's ("--master-key").
    [GeneratedRegex(@"(?<![A-Za-z?&/.-])(?<kind>admin|root|super ?user|master|bootstrap|set-?up|unseal|recovery|sign-?in|log-?in|access|auth(?:entication)?|api|initial|owner|operator|dashboard|activation|registration|invit(?:e|ation)|claim|pairing)[ _-](?:[a-z]+ )?(?<noun>token|key|secret|code|pin)(?![A-Za-z])(?: (?<number>\d{1,2})(?!\w))?", RegexOptions.IgnoreCase)]
    private static partial Regex Key();

    // What a sentence gives: ": x", "= x", "is x", "to "x"", only quotes or brackets around it, or nothing but a space right after the name.
    [GeneratedRegex(@"(?:(?<by>\s?[:=]|\s(?:is:?|to|with|in|at|from)(?=\s))\s*(?:[""'`\[<](?<quoted>[^\s""'`\]>]+)[""'`\]>]|(?<value>[^\s""'`\[<]+))|\s[""'`\[](?<quoted>[^\s""'`\]]+)[""'`\]](?!\s?[:=])|\G\s+(?<bare>[^\s""'`\[<:=]+)(?!\s?[:=]))")]
    private static partial Regex Given();

    // Who signs in: "username is: admin", "User 'admin'", "user admin, password …", "the elastic user", "Login: admin@example.org".
    // What's between never names a password or a key: what follows that is one.
    [GeneratedRegex(Named + @"(?i:user ?name|user|login|e-?mail(?: address)?|account)(?![A-Za-z])(?i:(?:(?!pass|pwd|token|key|secret|code|pin)[^:='""`\[.,]){0,30}?(?:\s?[:=]|\sis:?(?=\s))\s*[""'`\[]?(?<name>[\w.@+-]{2,64})|\s(?:is |with |provided\. Defaulting to )?[""'`\[](?<name>[\w.@+-]{2,64})[""'`\]]|\s(?<name>[\w.@+-]{2,64})(?=,?(?: and| with)?(?: the)? pass))|(?i:\bthe (?<name>[\w.-]{2,40}) user\b)")]
    private static partial Regex User();

    // Both at once: "Default credentials: admin / admin123", "basicAuth credentials are "admin:pass"".
    [GeneratedRegex(@"(?:credentials?|log ?in)\b[^:'""`/]{0,40}?(?:\s(?:are|is)\b|\s?[:=]|(?=\s[""'`]))\s*[""'`]?(?<user>[\w.@+-]{2,64})(?:\s?/\s?|:)(?<value>[^\s'""`),;]{3,64})", RegexOptions.IgnoreCase)]
    private static partial Regex Pair();

    // Jupyter's address with its token, on a line of its own.
    [GeneratedRegex(@"^(?:\[[^\]]*\]\s*)?(?:or\s+)?https?://[^\s?]+\?token=(?<value>[0-9a-f]{20,})$", RegexOptions.IgnoreCase)]
    private static partial Regex LinkToken();

    // What says a password is one to sign in to the app with.
    [GeneratedRegex(Begins + @"(?i:admin\w*|root|super ?user|initial\w*|default\w*|temporary|one-time|generated|random\w*|bootstrap|creat(?:ed|ing)|first|following|your|sign(?:ing)? ?in|log(?:ging)? ?in|credentials?|web ?ui|dashboard|user(?: ?name)?)" + Ends)]
    private static partial Regex SetUp();

    // What says it was made here, or is the one an app comes with.
    [GeneratedRegex(Begins + @"(?i:generated|random\w*|default\w*|creat(?:ed|ing)|initial\w*|temporary|new|your)" + Ends)]
    private static partial Regex Fresh();

    // What says it's another service's, or one that didn't work.
    [GeneratedRegex(Begins + @"(?i:data ?base|db|postgres\w*|mysql|mariadb|mongodb|redis|rabbitmq|amqp|smtp|imap|ldap|jwt|encrypt\w*|ssh|keystore|certificate|reset|forgot\w*|incorrect|invalid|wrong|fail\w*|denied|mismatch|expired|attempt\w*|deprecated)" + Ends)]
    private static partial Regex Others();

    // What a password's own line may be about: "Password hash: …", "Password length: …".
    [GeneratedRegex(@"\b(?:hash\w*|salt|length|policy|strength|hint)\b", RegexOptions.IgnoreCase)]
    private static partial Regex About();

    // Hidden (****, xxxxxx, [redacted]), cut (abc...) or a placeholder (<password>, ${PASSWORD}, %s, your-password).
    [GeneratedRegex(@"^(?:[*•xX.#?_-]+|[<{(\[$%].*|.*(?:\*{3}|•{3}|\.{3}|…).*|your[-_].*|.*redacted.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Masked();

    // A password that was hashed: bcrypt's, Argon2's, {SSHA}….
    [GeneratedRegex(@"^(?:\$\w{1,10}\$|\{[A-Z0-9-]+\}|(?:pbkdf2|scrypt|sha\d+)[:$_])", RegexOptions.IgnoreCase)]
    private static partial Regex Hash();

    // A variable's name, or a word in capitals: ADMIN_PASSWORD, STDOUT.
    [GeneratedRegex(@"^(?:[A-Z]+|[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+)$")]
    private static partial Regex InCapitals();
}
