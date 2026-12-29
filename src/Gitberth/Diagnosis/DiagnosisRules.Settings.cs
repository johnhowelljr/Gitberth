using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Detection;

namespace Gitberth.Diagnosis;

// Settings: what the app says is missing, and the example values nobody replaced.
public static partial class DiagnosisRules
{
    // A setting the log says is missing.
    private sealed record Missing(string Key, string Line, bool Guessed = false);

    private static IEnumerable<Finding> OfMissingSettings(DiagnosisFacts f)
    {
        var missing = MissingIn(f).DistinctBy(m => m.Key, StringComparer.Ordinal).ToList();
        if (missing.Count == 0) yield break;
        var link = new FindingLink("Environment", f.Page("environment"));
        var building = !f.Log.Started;
        // What a value needs besides when it's the build that reads it: only the running app gets one that's just set.
        var passed = building ? " with Pass to the build on" : "";
        string Asked(IReadOnlyList<Missing> of) => building && f.OwnDockerfile ? $" The Dockerfile has to ask for {(of.Count == 1 ? "it" : "them")} too: ARG {of[0].Key}, before the line that builds." : "";

        // Set, and still missing: the build doesn't get what's only for the running app; or it was set after this deploy.
        var there = missing.Where(m => f.Has(m.Key)).ToList();
        missing = missing.Except(there).ToList();
        var unbuilt = there.Where(m => building && f.Env.FirstOrDefault(e => e.Key == m.Key) is { BuildTime: false }).ToList();
        if (unbuilt.Count > 0)
        {
            var names = Join(unbuilt.Select(m => m.Key).ToList());
            yield return new Finding("build-variables", FindingLevel.Problem, $"The build doesn't get {names}",
                $"{names} {(unbuilt.Count == 1 ? "is" : "are")} set, but only the running app gets {(unbuilt.Count == 1 ? "it" : "them")}, and this app reads {(unbuilt.Count == 1 ? "it" : "them")} while it's built too.",
                $"Turn on Pass to the build for {(unbuilt.Count == 1 ? "it (the wrench" : "each (the wrench")} in its row on the Environment tab), and deploy it again."
                    + Asked(unbuilt))
            {
                Line = unbuilt[0].Line, Link = link,
                Fix = new($"Gitberth passes {names} to the build too, {ThenDeploys(f)}.", [.. unbuilt.Select(m => new FixStep.ToBuild(m.Key))]),
            };
        }
        else if (building && f.OwnDockerfile && there.Count > 0)
        {
            // It's passed, and a Dockerfile of the app's own takes only what it asks for by name.
            var names = Join(there.Select(m => m.Key).ToList());
            yield return new Finding("build-args", FindingLevel.Problem, $"Its Dockerfile doesn't take {names}",
                $"{names} {(there.Count == 1 ? "is" : "are")} passed to the build, and a Dockerfile only gets what it asks for with an ARG line.",
                $"Put ARG {there[0].Key} in the Dockerfile, before the line that builds and in the same stage{(there.Count == 1 ? "" : ", and one for each of the others")}. Then push.") { Line = there[0].Line };
        }
        else if (missing.Count == 0 && there.Where(m => f.SetSince(m.Key)).ToList() is { Count: > 0 } since)
        {
            var names = Join(since.Select(m => m.Key).ToList());
            var (what, how) = PutRightSince(f, $"{names} {(since.Count == 1 ? "wasn't set. It is now" : "weren't set. They are now")}");
            yield return new Finding("settings-since", FindingLevel.Problem, $"It was missing {names}", what, how) { Line = since[0].Line, Link = link, Fix = Again(f) };
        }
        if (missing.Count == 0) yield break;

        // A database's address: Gitberth can make the database.
        foreach (var m in missing.Where(m => DatabaseOf(m.Key) is not null).ToList())
        {
            missing.Remove(m);
            var kind = DatabaseOf(m.Key)!.Value;
            var text = DatabaseService.KindText(kind);
            yield return new Finding("database:" + m.Key, FindingLevel.Problem, "It has no database",
                $"It asks for {m.Key}, the address of its database, and that isn't set.",
                $"Add a {text} database on the Environment tab (Databases), or set {m.Key} to the address of one you have."
                    + (building ? $" The build needs it too: turn on Pass to the build for {m.Key}." : "") + Asked([m]))
            {
                Line = m.Line, Link = new("Databases", f.Page("environment#sec-env-databases")),
                Fix = NewDatabase(f, kind, m.Key, building),
            };
        }

        // A secret that's only its own: any long random value does.
        var secrets = missing.Where(m => OwnSecret().IsMatch(m.Key)).ToList();
        if (secrets.Count > 0)
        {
            missing = missing.Except(secrets).ToList();
            var names = Join(secrets.Select(m => m.Key).ToList());
            yield return new Finding("secrets", FindingLevel.Problem, secrets.Count == 1 ? $"It has no {names}" : "It has no secrets of its own yet",
                $"{names} {(secrets.Count == 1 ? "isn't" : "aren't")} set. " + (secrets[0].Key.EndsWith("_PASSWORD", StringComparison.Ordinal) && f.Kind == ProjectKind.Unknown
                    ? "It's the password the database gets the first time it starts; whatever connects to it needs it too."
                    : $"The app signs or locks its own data with {(secrets.Count == 1 ? "it" : "them")}, so it can be any long random value nobody else knows."),
                $"Set {(secrets.Count == 1 ? "it" : "each")} to a long random value on the Environment tab{passed}." + Asked(secrets))
            {
                Line = secrets[0].Line, Link = link,
                Fix = new($"Gitberth makes up a long random value for {names}, keeps it secret, {ThenDeploys(f)}.", [.. secrets.Select(m => new FixStep.Secret(m.Key, ShapeOf(m.Key, building || f.Kind == ProjectKind.Php), building))]),
            };
        }

        // Its own address, once it has one.
        foreach (var m in missing.Where(m => f.Domain is not null && OwnAddress().IsMatch(m.Key)).ToList())
        {
            missing.Remove(m);
            yield return new Finding("address:" + m.Key, FindingLevel.Problem, $"It doesn't know its own address",
                $"It asks for {m.Key}, the address people use for it, and that isn't set.", $"Set {m.Key} to https://{f.Domain} on the Environment tab{passed}." + Asked([m]))
            {
                Line = m.Line, Link = link,
                Fix = new($"Gitberth sets {m.Key} to https://{f.Domain}, {ThenDeploys(f)}.", [new FixStep.Variable(m.Key, $"https://{f.Domain}", building || EnvRules.IsBuildTimePrefix(m.Key))]),
            };
        }

        // What only its owner knows.
        if (missing.Count > 0)
        {
            var many = missing.Count > 1;
            var names = Join(missing.Select(m => m.Key).ToList());
            yield return new Finding("settings", FindingLevel.Problem, many ? $"It needs {N(missing.Count)} settings it doesn't have" : $"It needs {names}",
                $"{(building ? "Its build" : "It")} stops until {(many ? "these are" : "this is")} set: {names}."
                    + (missing.Any(m => m.Guessed) ? " The log names them without their section, so the names are the ones .NET apps usually use." : ""),
                $"Only you know {(many ? "their values" : "its value")}. Type {(many ? "them" : "it")} here, or on the Environment tab{passed}." + Asked(missing))
            {
                Line = missing[0].Line, Link = link,
                Fix = new($"Gitberth saves {(many ? "them" : "it")} on the Environment tab{(building ? " for the app and its build" : "")}, {ThenDeploys(f)}.",
                    [.. missing.Select(m => new FixStep.Ask(m.Key, Security.Masking.IsSecretName(m.Key), HintOf(m.Key), building || EnvRules.IsBuildTimePrefix(m.Key)))], SaveAnd(f)),
            };
        }
    }

    // Every name the log says is missing: from the app's own output once it started, else from its build's.
    private static IEnumerable<Missing> MissingIn(DiagnosisFacts f)
    {
        var lines = WithoutCode(f.Log.Started ? f.Log.App : f.Log.Build);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            // .NET's options, checked at start: "failed for 'StripeOptions' members: 'SecretKey' with the error: …".
            foreach (Match m in DotNetOptions().Matches(line))
                foreach (var member in m.Groups["members"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    yield return new($"{Section().Replace(m.Groups["options"].Value, "")}__{member.Replace(".", "__", StringComparison.Ordinal)}", LogText.Quote(line, m), Guessed: true);
            // A .NET setting by its path: "Email:Host is missing".
            foreach (Match m in DotNetSetting().Matches(line))
                yield return new(m.Groups["key"].Value.Replace(":", "__", StringComparison.Ordinal), LogText.Quote(line, m));
            foreach (Match m in MissingVariable().Matches(line))
                foreach (Capture c in m.Groups["key"].Captures)
                    if (!NotAVariable.Contains(c.Value)) yield return new(c.Value, LogText.Quote(line, m));
            // "Missing environment variables:", then one on each line.
            if (line.Length < 200 && line.EndsWith(':') && NamesFollow().IsMatch(line))
                foreach (var name in lines.Skip(i + 1).Select(l => ListedName().Match(l)).TakeWhile(m => m.Success).Select(m => m.Groups["key"].Value))
                    yield return new(name, $"{LogText.Quote(line)} {name}");
            // Pydantic's settings: the field on a line of its own, then "Field required".
            if (i > 0 && line.StartsWith("Field required [type=missing", StringComparison.Ordinal) && FieldName().IsMatch(lines[i - 1]))
                yield return new(lines[i - 1].ToUpperInvariant(), $"{lines[i - 1]}: Field required");
            // MySQL's image and MariaDB's, which name the variable on the lines after it.
            if (line.Contains("password option is not specified", StringComparison.Ordinal))
                yield return new(lines.Skip(i).Any(l => l.Contains("MARIADB_ROOT_PASSWORD", StringComparison.Ordinal)) ? "MARIADB_ROOT_PASSWORD" : "MYSQL_ROOT_PASSWORD", LogText.Quote(line));
            foreach (var (pattern, key) in Known)
                if (line.Contains(pattern, StringComparison.OrdinalIgnoreCase)) yield return new(key, LogText.Quote(line));
        }
    }

    // Words in capitals that a "… is required" says without meaning a variable.
    private static readonly HashSet<string> NotAVariable = new(StringComparer.Ordinal)
    {
        "ERROR", "WARN", "WARNING", "INFO", "FATAL", "DEBUG", "HTTP", "HTTPS", "SQL", "API", "URL", "JSON", "NODE_ENV", "PORT", "PATH", "HOME", "TLS", "SSL", "POST", "GET", "ID",
    };

    // What frameworks and images say about a setting of their own, and its variable.
    private static readonly (string Says, string Key)[] Known =
    [
        ("MissingSecret: Please define a `secret`", "AUTH_SECRET"),
        ("[next-auth][error][NO_SECRET]", "NEXTAUTH_SECRET"),
        ("Missing `secret_key_base` for 'production'", "SECRET_KEY_BASE"),
        ("No application encryption key has been specified", "APP_KEY"),
        ("superuser password is not specified", "POSTGRES_PASSWORD"),
        ("The SECRET_KEY setting must not be empty", "SECRET_KEY"),
        ("a 'secret' option is required for sessions", "SESSION_SECRET"),
        ("secret option required for sessions", "SESSION_SECRET"),
    ];

    /// <summary>The kind of database a variable's name asks for; null when it isn't a database's address, or needs another form than a URL (.NET's).</summary>
    internal static DatabaseKind? DatabaseOf(string key) =>
        DatabaseUrl().Match(key) is not { Success: true } m ? null
        : m.Groups["mongo"].Success ? DatabaseKind.MongoDb
        : m.Groups["redis"].Success ? DatabaseKind.Redis
        : m.Groups["mysql"].Success ? DatabaseKind.MySql
        : DatabaseKind.Postgres;

    private static SecretShape ShapeOf(string key, bool php) =>
        key == "SECRET_KEY_BASE" ? SecretShape.LongHex : key == "APP_KEY" && php ? SecretShape.Laravel : SecretShape.Hex;

    private static string? HintOf(string key) =>
        key.EndsWith("ConnectionString", StringComparison.OrdinalIgnoreCase) || key.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase) ? "Host=…;Database=…;Username=…;Password=…, or Data Source=/data/app.db"
        : key.EndsWith("URL", StringComparison.OrdinalIgnoreCase) || key.EndsWith("URI", StringComparison.OrdinalIgnoreCase) ? "https://…" : null;

    // Values left as the example has them.
    private static IEnumerable<Finding> OfExampleValues(DiagnosisFacts f)
    {
        var link = new FindingLink("Environment", f.Page("environment"));
        foreach (var e in f.Env)
        {
            var value = e.Value.Trim();
            var address = ExampleAddress().IsMatch(value) || OwnAddress().IsMatch(e.Key) && LocalAddress().IsMatch(value);
            if (!address && !ExampleValue().IsMatch(value)) continue;
            // Its real domain may look like an example's (yourtrips.com).
            if (f.Domain is { } real && value.Contains(real, StringComparison.OrdinalIgnoreCase)) continue;
            if (address && OwnAddress().IsMatch(e.Key))
                yield return new Finding("address:" + e.Key, FindingLevel.Advice, $"{e.Key} isn't its real address",
                    $"It's set to {value}, so the links the app puts in its pages and emails lead nowhere.",
                    f.Domain is { } d ? $"Set it to https://{d} on the Environment tab." : "Set it to the address people use, on the Environment tab.")
                {
                    Link = link,
                    Fix = f.Domain is not { } domain ? null
                        : new($"Gitberth sets {e.Key} to https://{domain}, {ThenDeploys(f)}.", [new FixStep.Variable(e.Key, $"https://{domain}", e.BuildTime)]),
                };
            else
            {
                var own = OwnSecret().IsMatch(e.Key);
                yield return new Finding("example:" + e.Key, FindingLevel.Advice, $"{e.Key} still has its example value",
                    (Security.Masking.IsSecret(e.Key, value) || e.Secret ? "It's set to an example, not a value of its own" : $"It's set to {value}, which is an example, not a value of its own")
                        + (own ? ", so anyone who has read the example can sign in as anyone." : "."),
                    own ? "Set it to a long random value on the Environment tab." : "Set it to the real one on the Environment tab.")
                {
                    Link = link,
                    // A new secret signs everyone out, so it's said; anything else only its owner knows.
                    Fix = own ? new($"Gitberth makes up a long random value for {e.Key}, {ThenDeploys(f)}. Whoever is signed in signs in again.", [new FixStep.Secret(e.Key, ShapeOf(e.Key, f.Kind == ProjectKind.Php))])
                        : new($"Gitberth saves it on the Environment tab, {ThenDeploys(f)}.", [new FixStep.Ask(e.Key, e.Secret || Security.Masking.IsSecretName(e.Key), HintOf(e.Key), e.BuildTime)], SaveAnd(f)),
                };
            }
        }
    }

    [GeneratedRegex(@"failed for '(?<options>\w+)' members: '(?<members>[\w., ]+)' with the error")]
    private static partial Regex DotNetOptions();

    // What .NET's option classes end with, which their section's name leaves out: DatabaseOptions is Database.
    [GeneratedRegex("(?<=.)(Options|Settings|Configuration|Config)$")]
    private static partial Regex Section();

    [GeneratedRegex(@"(?<![\w:/.])(?<key>[A-Z][A-Za-z0-9]*(?::[A-Z][A-Za-z0-9]*)+)['""`]? (?:is|was) (?:missing|not (?:set|configured|found|provided)|required|empty|null)\b")]
    private static partial Regex DotNetSetting();

    // A variable by its name, as each language's code, and the libraries that check them, say that it isn't there.
    [GeneratedRegex("""
        Environment\ variable\ not\ found:\ (?<key>[A-Z][A-Z0-9_]+)
        | KeyError:\ '(?<key>[A-Z][A-Z0-9_]+)'
        | key\ not\ found:\ "(?<key>[A-Z][A-Z0-9_]+)"
        | \b(?<key>[A-Z][A-Z0-9_]+)\ not\ found\.\ Declare\ it\ as\ envvar
        | (?i:missing(?:\ required)?\ (?:environment\ |env\ |config(?:uration)?\ )?(?:variables?|vars?|settings?)(?:\(s\))?:?)\s+["'`]?(?<key>[A-Z][A-Z0-9_]+)\b(?:["'`]?(?:,|,?\ and\b)\ *["'`]?(?<key>[A-Z][A-Z0-9_]+)\b)*
        | (?i:environment\ variable|env\ var(?:iable)?|required\ key|variable)\ ["'`]?(?<key>[A-Z][A-Z0-9_]+)["'`]?\ (?i:is\ |was\ |must\ be\ |has\ not\ been\ )?(?i:not\ set|not\ defined|not\ provided|not\ present|missing|required|undefined|empty|set|defined|provided)
        | (?:(?<![\w./-])|(?<=\benv\.))["'`]?(?<key>[A-Z][A-Z0-9]*_[A-Z0-9_]+)["'`]?\ (?i:env(?:ironment)?\ var(?:iable)?\ )?(?i:is\ not\ (?:set|defined|configured)|isn't\ set|is\ (?:required|missing|undefined)|must\ be\ (?:set|defined|provided|specified)|not\ set|not\ provided|environment\ variable\ is\ missing)
        | ^["']?(?<key>[A-Z][A-Z0-9]*_[A-Z0-9_]+)["']?:\ (?:\[\ ?['"]Required['"]|undefined$|(?i:required)$|Invalid\ input:\ expected\ \w+,\ received\ undefined)
        | Could\ not\ resolve\ placeholder\ '(?<key>[A-Z][A-Z0-9_]+)'
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex MissingVariable();

    // The words before a list of names: "Missing required environment variables:".
    [GeneratedRegex(@"\b(?:missing|required|unset|undefined)\b.*\b(?:variables?|vars|settings)\b.*:$", RegexOptions.IgnoreCase)]
    private static partial Regex NamesFollow();

    // A name in it, on a line of its own: "- DATABASE_URL", "* SESSION_SECRET (at least 32 characters)".
    [GeneratedRegex("^(?:[-*•✗✘❌]\\s*)?[\"'`]?(?<key>[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+)[\"'`]?(?:,|\\s*[:(-].*)?$")]
    private static partial Regex ListedName();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]*$")]
    private static partial Regex FieldName();

    // The variables whose value is a database's address as a URL.
    [GeneratedRegex("^(?:(?<mongo>MONGO(?:DB)?)|(?<redis>REDIS|KV|VALKEY)|(?<mysql>MYSQL|MARIADB)|DATABASE|DB|POSTGRES(?:QL)?|PG)_(?:PRISMA_)?(?:URL|URI|CONNECTION_STRING|DSN)$")]
    private static partial Regex DatabaseUrl();

    // Secrets an app only shares with itself: nobody has to be asked for them. Not a client's secret or a webhook's.
    [GeneratedRegex("""
        ^(?:(?:NEXT|BETTER_)?AUTH_SECRET|(?:DJANGO_|FLASK_|APP_)?SECRET_KEY(?:_BASE)?|APP_(?:KEY|SECRET)|(?:SESSION|COOKIE|CSRF|PAYLOAD|CRON|JWT|JWT_REFRESH|REFRESH_TOKEN|ACCESS_TOKEN)_(?:SECRET|KEY|PASSWORD)|JWT_SECRET_KEY
        |HASH_SALT|POSTGRES_PASSWORD|(?:MYSQL|MARIADB)_ROOT_PASSWORD|(?:Jwt|JWT|Auth|Session)\w*__(?:Secret|Key|SecretKey|SigningKey))$
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex OwnSecret();

    // The variables that hold the app's own public address: APP_URL, NEXT_PUBLIC_SITE_URL, FrontEnd__PublicUrl. Not an API's.
    [GeneratedRegex(@"^(?:(?:NEXT_PUBLIC|VITE|PUBLIC|NUXT_PUBLIC|REACT_APP)_)?(?:APP|SITE|BASE|PUBLIC|WEBSITE|WEB|ROOT|FRONTEND|CLIENT|NEXTAUTH|AUTH|BETTER_AUTH|CANONICAL)_(?:BASE_)?(?:URL|ORIGIN)$|__(?:Public|Base|Site|App|Frontend|Website)(?:Base)?Url$")]
    private static partial Regex OwnAddress();

    [GeneratedRegex(@"^https?://(?:www\.)?(?:<[^>]*>|your[-_.]?\w[\w.-]*|my-?(?:app|site|domain)\.(?:com|example)|(?:[\w-]+\.)?example\.(?:com|org|net))(?::\d+)?(?:/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ExampleAddress();

    [GeneratedRegex(@"^https?://(?:localhost|127\.0\.0\.1|0\.0\.0\.0)(?::\d+)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex LocalAddress();

    [GeneratedRegex(@"^(?:change[-_ ]?(?:me|this)(?![a-z0-9]).*|replace[-_ ]?(?:me|this|with)(?![a-z0-9]).*|your[-_ ](?!name\b)[\w -]+|<[^<>]+>|x{3,}|placeholder|insert[-_ ][\w -]+|todo)$", RegexOptions.IgnoreCase)]
    private static partial Regex ExampleValue();
}
