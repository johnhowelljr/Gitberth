using System.Globalization;
using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Databases;

namespace Gitberth.Diagnosis;

// Addresses: a database it can't reach or sign in to, the port it listens on, and its health URL.
public static partial class DiagnosisRules
{
    // Each kind's usual port, which is all a refused connection says about what was meant.
    private static readonly Dictionary<string, DatabaseKind> DatabasePorts = new(StringComparer.Ordinal)
    {
        ["5432"] = DatabaseKind.Postgres, ["3306"] = DatabaseKind.MySql, ["6379"] = DatabaseKind.Redis, ["27017"] = DatabaseKind.MongoDb,
    };

    private static IEnumerable<Finding> OfDatabase(DiagnosisFacts f)
    {
        // The tables aren't there yet: the framework's own command makes them.
        if (First(f.Log.App, NoTable()) is { } none)
        {
            var command = MigrateCommand(f);
            var link = new FindingLink("Release command", f.Page("settings#sec-release"));
            yield return new Finding("migrate", FindingLevel.Problem, "Its database has no tables yet",
                "It reached its database, and the table it asked for isn't there: the command that makes the tables hasn't run.",
                command is null ? "Set the command that makes your tables as the app's release command (Settings › Release command): it runs before each new version takes over."
                    : $"Set {command} as the app's release command (Settings › Release command): it runs before each new version takes over.")
            {
                Line = LogText.Quote(none.Line, none.Match), Link = link,
                Fix = command is null || f.ReleaseCommand is { Length: > 0 } ? null
                    : new($"Gitberth runs {command} before each new version takes over, {ThenDeploys(f)}.", [new FixStep.Release(command)]),
            };
        }

        if (First(f.Log.App, WrongPassword()) is { } wrong)
            yield return new Finding("database-password", FindingLevel.Problem, "Its database refused the user name or password",
                "It reached the database, and the sign-in in its settings isn't right.",
                "Correct the password in the setting that has the database's address (Environment). A database's password is set when it's first made: changing the variable of a Postgres or MySQL container later doesn't change it.")
            {
                Line = LogText.Quote(wrong.Line, wrong.Match), Link = new("Environment", f.Page("environment")),
            };

        if (First(f.Log.App, NoSsl()) is { } plain)
        {
            var asks = f.Env.FirstOrDefault(e => e.Value.Contains("sslmode=require", StringComparison.OrdinalIgnoreCase));
            yield return new Finding("database-ssl", FindingLevel.Problem, "Its database doesn't encrypt connections",
                "The app only connects to a database that encrypts the connection, and this one doesn't offer that. On the server's own network nothing leaves it.",
                asks is null ? "Have the app connect without it: take ssl out of the code's database settings, or sslmode=require out of the database's address."
                    : $"Take sslmode=require out of {asks.Key} (Environment).")
            {
                Line = LogText.Quote(plain.Line, plain.Match), Link = new("Environment", f.Page("environment")),
                Fix = asks is null ? null : new($"Gitberth sets sslmode to disable in {asks.Key}, {ThenDeploys(f)}.",
                    [new FixStep.Variable(asks.Key, asks.Value.Replace("sslmode=require", "sslmode=disable", StringComparison.OrdinalIgnoreCase), asks.BuildTime)]),
            };
        }

        if (First(f.Log.App, NoDatabase()) is { } unmade)
        {
            var name = Of(unmade.Match, "name");
            var from = f.Env.FirstOrDefault(e => KindOfUrl(e.Value) is not null && e.Value.Contains("/" + name, StringComparison.Ordinal));
            yield return new Finding("no-database", FindingLevel.Problem, $"Its database server has no database called {name}",
                $"It reached the server and signed in, and there's no {name} on it.",
                $"Make {name} on that server, or correct the name at the end of the address in {from?.Key ?? "the setting that has it"} (Environment).")
            {
                Line = LogText.Quote(unmade.Line, unmade.Match), Link = new("Environment", f.Page("environment")),
            };
        }

        if (First(f.Log.App, Refused()) is { } refused)
        {
            var port = Of(refused.Match, "port");
            var kind = DatabasePorts[port];
            var line = LogText.Quote(refused.Line, refused.Match);
            var text = DatabaseService.KindText(kind);
            var link = new FindingLink("Databases", f.Page("environment#sec-env-databases"));
            // Gitberth's database for it is there, under another variable than the one it reads.
            if (f.Databases.FirstOrDefault(d => Same(d.Kind, kind)) is { Variable: { Length: > 0 } made })
            {
                yield return new Finding("database", FindingLevel.Problem, "It looks for its database in its own container",
                    $"It connects to localhost, which is the container itself. Its {text} database's address is in {made}, and the app doesn't read it from there.",
                    $"Have the app read {made}, or change the variable's name to the one the app reads (Environment › Databases).") { Line = line, Link = link };
                yield break;
            }
            // The variable that says localhost: a URL can be replaced by the new database's. .NET's Host=… can't.
            var local = f.Env.FirstOrDefault(e => LocalDatabase().Match(e.Value) is { Success: true } m && (m.Groups["port"].Value is "" || m.Groups["port"].Value == port) && UrlOf(kind, e.Value));
            var other = local is null ? f.Env.FirstOrDefault(e => e.Value.Contains("localhost", StringComparison.OrdinalIgnoreCase) && e.Value.Contains('=')) : null;
            var variable = local?.Key ?? DatabaseService.DefaultVariable(kind);
            yield return new Finding("database:" + variable, FindingLevel.Problem, $"There's no {text} where it looks for one",
                "It connects to localhost, which inside a container is the container itself" + (local is not null ? $" ({local.Key} says so)." : other is not null ? $" ({other.Key} says so)." : "."),
                $"Add a {text} database (Environment › Databases), or point the app's setting at the one you have by its container's name or address.")
            {
                Line = line, Link = link,
                Fix = other is not null ? null : NewDatabase(f, kind, variable),
            };
        }
        // A name nobody answers to: db, postgres, as in the compose.yaml it came from.
        else if (First(f.Log.App, NoHost()) is { } nobody && Of(nobody.Match, "host") is { Length: > 0 } host)
        {
            var named = f.Env.FirstOrDefault(e => HostIn(e.Value, host));
            var kind = named is null ? null : DatabaseOf(named.Key) ?? KindOfUrl(named.Value);
            // nginx has it in a file of its own.
            var where = Of(nobody.Match, "file") is { Length: > 0 } file ? file : named?.Key;
            yield return new Finding("host:" + host, FindingLevel.Problem, $"It can't find {host}",
                $"It connects to {host}{(named is null ? "" : $", from {named.Key}")}, and nothing by that name answers on this server's network."
                    + (host.Contains('.') ? "" : " A name like that usually comes from a compose.yaml, where it's another container."),
                kind is { } k ? $"Add a {DatabaseService.KindText(k)} database (Environment › Databases), or put the right address in {named!.Key}."
                    : $"Put the right address in {where ?? "the setting that names it"}{(where == named?.Key ? " (Environment)" : "")}. A container on this server answers by its own name.")
            {
                Line = LogText.Quote(nobody.Line, nobody.Match), Link = where == named?.Key ? new("Environment", f.Page("environment")) : null,
                Fix = kind is { } made && !host.Contains('.') ? NewDatabase(f, made, named!.Key) : null,
            };
        }
        // Another service it needs, at an address where nothing listens.
        else if (First(f.Log.App, NobodyListens()) is { } silent)
        {
            var address = Of(silent.Match, "address");
            if (silent.Match.Groups["unknown"].Success)
            {
                yield return new Finding("unanswered", FindingLevel.Problem, "It can't find something it needs",
                    "It connects to it by name as it starts, and nothing answers by that name on this server's network.",
                    "See which setting has that address, and put the right one there (Environment). A container on this server answers by its own name.")
                {
                    Line = LogText.Quote(silent.Line, silent.Match), Link = new("Environment", f.Page("environment")),
                };
                yield break;
            }
            var port = address[(address.LastIndexOf(':') + 1)..];
            var own = address.Length > 0 && (LoopbackHost(address[..address.LastIndexOf(':')]) || address.StartsWith("::1", StringComparison.Ordinal));
            var named = address.Length == 0 ? null : f.Env.FirstOrDefault(e => e.Value.Contains(":" + port, StringComparison.Ordinal) && (!own || e.Value.Contains("localhost", StringComparison.OrdinalIgnoreCase) || e.Value.Contains("127.0.0.1", StringComparison.Ordinal)));
            yield return new Finding("unanswered", FindingLevel.Problem, address.Length > 0 ? $"Nothing answers at {address}" : "Something it needs doesn't answer",
                $"It connects there as it starts{(named is null ? "" : $" ({named.Key} says so)")}, and nothing listens{(address.Length > 0 ? " at that address" : "")}."
                    + (own ? " Inside a container, localhost is the container itself, not the server." : ""),
                $"Put the right address in {named?.Key ?? "the setting that has it"} (Environment). A container on this server answers by its own name. If it's right, start what should answer there.")
            {
                Line = LogText.Quote(silent.Line, silent.Match), Link = new("Environment", f.Page("environment")),
            };
        }
        else if (NotAnAddress(f) is { } bad) yield return bad;
    }

    // A setting that should hold a whole address, and holds part of one or nothing.
    private static Finding? NotAnAddress(DiagnosisFacts f)
    {
        if (First(f.Log.App, NoUrl()) is not { } bad) return null;
        var input = Of(bad.Match, "input") is { Length: > 0 } said ? said : f.Log.App.Select(l => UrlInput().Match(l)).FirstOrDefault(m => m.Success) is { } m ? Of(m, "input") : null;
        var line = LogText.Quote(bad.Line, bad.Match);
        var link = new FindingLink("Environment", f.Page("environment"));
        var given = input is null or "undefined" or "null" ? null : input;
        // The setting it's from: the one with that value; when the log doesn't say it, one that should be an address and isn't.
        var setting = given is not null ? f.Env.FirstOrDefault(e => e.Value == given) : f.Env.FirstOrDefault(e => HoldsAddress().IsMatch(e.Key) && e.Value.Length > 0 && !e.Value.Contains("://", StringComparison.Ordinal));
        if (input is "undefined" or "null" || setting is null)
            return new Finding("address", FindingLevel.Problem, given is null ? "It needs an address it wasn't given" : "An address it was given isn't a whole one",
                given is null ? "The code reads an address from a setting, and there's nothing in it." : "It has to begin with https://, or with what its kind of address begins with (postgres://, redis://).",
                "See which variable the code reads there, and set it to the whole address on the Environment tab.") { Line = line, Link = link };
        var whole = HostName().IsMatch(setting.Value) ? $"https://{setting.Value}" : null;
        return new Finding("address:" + setting.Key, FindingLevel.Problem, $"{setting.Key} isn't a whole address",
            "It has to begin with https://, or with what its kind of address begins with (postgres://, redis://), and it doesn't.",
            // Never what it's set to: it may be a secret, and whoever reads this may not be one to see those.
            whole is null ? $"Set {setting.Key} to the whole address on the Environment tab." : $"Put https:// in front of what {setting.Key} has on the Environment tab.")
        {
            Line = line, Link = link, Fix = whole is null ? null : new($"Gitberth puts https:// in front of it, {ThenDeploys(f)}.", [new FixStep.Variable(setting.Key, whole, setting.BuildTime)]),
        };
    }

    // A database of its own; null for an app on another server, where only Postgres and Redis are made.
    /// <param name="building">The build reads its address too.</param>
    private static FindingFix? NewDatabase(DiagnosisFacts f, DatabaseKind kind, string variable, bool building = false) =>
        f.OnServer && kind is not (DatabaseKind.Postgres or DatabaseKind.Redis) ? null
            : new($"Gitberth makes a {DatabaseService.KindText(kind)} database for {f.Name}{(f.OnServer ? "" : " on this server")}, puts its address in {variable}{(building ? " for the app and its build" : "")}, {ThenDeploys(f)}.",
                building ? [new FixStep.Database(kind, variable), new FixStep.ToBuild(variable)] : [new FixStep.Database(kind, variable)]);

    private static bool Same(DatabaseKind made, DatabaseKind asked) =>
        made == asked || asked == DatabaseKind.MySql && made == DatabaseKind.MariaDb;

    // Its value is this kind's own URL, so another one of them can take its place.
    private static bool UrlOf(DatabaseKind kind, string value) => KindOfUrl(value) is { } k && Same(k, kind);

    private static DatabaseKind? KindOfUrl(string value) => DatabaseScheme().Match(value) is { Success: true } m
        ? m.Groups["scheme"].Value.ToLowerInvariant() switch
        {
            "redis" or "rediss" => DatabaseKind.Redis,
            "mysql" or "mysql2" or "mariadb" => DatabaseKind.MySql,
            "mongodb" => DatabaseKind.MongoDb,
            _ => DatabaseKind.Postgres,
        } : null;

    private static bool HostIn(string value, string host)
    {
        for (var at = value.IndexOf(host, StringComparison.OrdinalIgnoreCase); at >= 0; at = value.IndexOf(host, at + 1, StringComparison.OrdinalIgnoreCase))
            if ((at == 0 || "/@=,;".Contains(value[at - 1])) && (at + host.Length == value.Length || "/:;,?".Contains(value[at + host.Length]))) return true;
        return false;
    }

    // The command each framework makes its tables with, from what the log and the kind of project say it is.
    private static string? MigrateCommand(DiagnosisFacts f)
    {
        var app = f.Log.App.ToList();
        bool Says(string words) => app.Any(l => l.Contains(words, StringComparison.OrdinalIgnoreCase));
        return Says("prisma") ? "npx prisma migrate deploy"
            : Says("django") ? "python manage.py migrate --noinput"
            : Says("ActiveRecord") || Says("PG::UndefinedTable") ? "bin/rails db:migrate"
            : Says("Illuminate\\") ? "php artisan migrate --force" : null;
    }

    private static IEnumerable<Finding> OfPorts(DiagnosisFacts f)
    {
        // Another container, or the server itself, has the port it publishes: Docker's words, not the app's.
        if (f.Error is { } refusal && First(refusal.Split('\n'), PortTaken()) is { } taken && int.TryParse(Of(taken.Match, "port"), NumberStyles.None, CultureInfo.InvariantCulture, out var host)
            && (f.Settings.Ports.Count == 0 || f.Settings.Ports.Any(p => p.HostPort == host)))
        {
            yield return new Finding("port-taken", FindingLevel.Problem, $"Port {N(host)} on this server is taken",
                $"{f.Name} publishes port {N(host)} of the server, and something else there has it already.",
                "Give it another host port on the Network tab, or stop what has it.")
            {
                Line = LogText.Quote(taken.Line, taken.Match), Link = new("Network", f.Page("network")),
                Fix = f.Settings.Ports.Any(p => p.HostPort == host) ? new($"Gitberth gives it a free host port, {ThenDeploys(f)}.", [new FixStep.OtherHostPort(host)]) : null,
            };
            yield break;
        }
        // Two in the container that want the same port, or a port only root may have.
        if (First(f.Log.App, InUse()) is { } inUse)
        {
            var port = Of(inUse.Match, "port");
            var shared = f.Settings.NetworkMode == "host";
            yield return new Finding("port-in-use", FindingLevel.Problem, $"{(port.Length > 0 ? $"Port {port}" : "The port it listens on")} is taken {(shared ? "on the server" : "inside its container")}",
                shared ? "It uses the server's own network, and something else on the server listens on that port." : "Something in the container listens there already. Often the program is started twice, or its command starts two servers on one port.",
                shared ? "Give it another port (PORT on the Environment tab, if it reads that), or stop what has it." : "Start one server in the container, or give the second one a port of its own.")
            {
                Line = LogText.Quote(inUse.Line, inUse.Match), Link = shared ? new("Environment", f.Page("environment")) : null,
            };
            yield break;
        }
        if (First(f.Log.App, PortDenied()) is { } low && int.TryParse(Of(low.Match, "port"), NumberStyles.None, CultureInfo.InvariantCulture, out var under) && under < 1024)
        {
            // It listens where PORT says, which is its web port.
            var told = f.WebPort == under && f.Log.Ran?.Contains($"-e PORT={N(under)} ", StringComparison.Ordinal) == true;
            yield return new Finding("low-port", FindingLevel.Problem, $"It isn't allowed to listen on port {N(under)}",
                "Only root may use a port under 1024 there, and the program runs as another user.", "Have it listen on a higher one, like 8080, and set that as its web port (Network).")
            {
                Line = LogText.Quote(low.Line, low.Match), Link = new("Network", f.Page("network")),
                Fix = told ? new($"Gitberth sets its web port to 8080, which it's told in PORT, {ThenDeploys(f)}.", [new FixStep.WebPort(8080)]) : null,
            };
            yield break;
        }

        // It listens where nobody comes: Gitberth's own check says so, else the app does as it starts.
        if (f.WebPort is not { } web || f.Error is null || !Unanswered().IsMatch(f.Error)) yield break;
        var said = Elsewhere().Match(f.Error);
        var ports = said.Success ? [.. Numbers().Matches(said.Groups["ports"].Value).Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture))]
            : f.Log.App.SelectMany(l => Listening().Matches(l)).Select(m => (Port: int.Parse(Of(m, "port"), CultureInfo.InvariantCulture), Host: Of(m, "host")))
                .Where(p => p.Port is > 0 and < 65536 && !LoopbackHost(p.Host)).Select(p => p.Port).Distinct().ToList();
        var inside = said.Groups["inside"].Success || !said.Success && ports.Count == 0
            && f.Log.App.SelectMany(l => Listening().Matches(l)).Any(m => LoopbackHost(Of(m, "host")));
        var line = said.Success ? f.Error : f.Log.App.FirstOrDefault(l => Listening().IsMatch(l)) ?? f.Error;
        if (inside)
        {
            var bind = Bind(f);
            yield return new Finding("listens-inside", FindingLevel.Problem, "It only answers inside its own container",
                "It listens on localhost (127.0.0.1), so nothing outside the container reaches it: not Gitberth's check, nor a visitor.",
                bind is { } b ? $"Set {b.Key} to {b.Value} (Environment), or have its start command listen on 0.0.0.0." : "Have it listen on 0.0.0.0 and on the port in $PORT: most frameworks have a --host option for its start command.")
            {
                Line = LogText.Quote(line), Link = new("Environment", f.Page("environment")),
                Fix = bind is { } v ? new($"Gitberth sets {v.Key} to {v.Value}, {ThenDeploys(f)}.", [new FixStep.Variable(v.Key, v.Value)]) : null,
            };
        }
        else if (ports.Count == 1 && ports[0] != web)
            yield return new Finding("web-port", FindingLevel.Problem, $"It listens on port {N(ports[0])}, not {N(web)}",
                $"Its web port is {N(web)}, where Gitberth and its visitors look for it, and it answers on {N(ports[0])}.",
                $"Set its web port to {N(ports[0])} on the Network tab, or have it listen on the port in $PORT.")
            {
                Line = LogText.Quote(line), Link = new("Network", f.Page("network")),
                Fix = new($"Gitberth sets its web port to {N(ports[0])}, {ThenDeploys(f)}.", [new FixStep.WebPort(ports[0])]),
            };
        else if (ports.Count == 0 && f.Error.Contains("didn't open port", StringComparison.Ordinal))
            yield return new Finding("no-port", FindingLevel.Problem, $"It never opened port {N(web)}",
                $"It was running, and nothing in it answered on {N(web)}, its web port, before the time was up.",
                "Have it listen on 0.0.0.0, on the port in $PORT. If it isn't a website (a worker, a bot), take its web port away on the Network tab.")
            {
                Line = LogText.Quote(f.Error), Link = new("Network", f.Page("network")),
            };
    }

    // The deploy's own error, then the log's lines: Docker's words are in the first.
    private static IEnumerable<string> Ends(DiagnosisFacts f) => f.Error is { } e ? [.. e.Split('\n').Select(DockersOwn), .. f.Log.Said] : f.Log.Said;

    private static bool LoopbackHost(string host) => host is "localhost" or "127.0.0.1" or "[::1]";

    // The variable that has its framework listen for everyone, when it reads one.
    private static (string Key, string Value)? Bind(DiagnosisFacts f)
    {
        var app = f.Log.App.ToList();
        bool Says(string words) => app.Any(l => l.Contains(words, StringComparison.OrdinalIgnoreCase));
        return Says("uvicorn") ? ("UVICORN_HOST", "0.0.0.0")
            : Says("* Running on") || Says("Serving Flask app") ? ("FLASK_RUN_HOST", "0.0.0.0")
            : Says("Next.js") || Says("Nuxt") || Says("Listening on http") && f.Kind is Detection.ProjectKind.NodeServer ? ("HOST", "0.0.0.0")
            : Says("Now listening on: http://localhost") && f.WebPort is { } port ? ("ASPNETCORE_URLS", $"http://+:{N(port)}")
            : null;
    }

    private static IEnumerable<Finding> OfHealthUrl(DiagnosisFacts f)
    {
        if (f.Error is null || HealthFailed().Match(f.Error) is not { Success: true } m) yield break;
        var path = f.HealthPath is { Length: > 0 } p ? p : m.Groups["path"].Value;
        var status = m.Groups["status"].Value;
        var link = new FindingLink("Health", f.Page("settings#sec-health"));
        // Django and Rails answer only to the names on a list of theirs.
        if (First(f.Log.App, HostRefused()) is { } stranger)
        {
            var name = Of(stranger.Match, "host");
            var django = stranger.Match.Groups["django"].Success;
            yield return new Finding("allowed-hosts", FindingLevel.Problem, $"It doesn't answer to {name}",
                $"The app only answers to the names in its own list, and Gitberth's check asks it by {name}.",
                django ? $"Add {name.Split(':')[0]} to ALLOWED_HOSTS in Django's settings, next to its domain, and push." : $"Add {name.Split(':')[0]} to config.hosts in Rails' settings for production, next to its domain, and push.")
            {
                Line = LogText.Quote(stranger.Line, stranger.Match), Link = link,
            };
            yield break;
        }
        if (status is "404" or "401" or "403" or "405")
            yield return new Finding("health-url", FindingLevel.Problem, status == "404" ? $"It has no page at {path}" : $"Its health URL {path} needs a sign-in",
                $"Gitberth asks for {path} before the new version takes over, and the app answered {status}. The app itself runs.",
                "Set the health URL to an address anyone may open (Settings › Health), or leave it empty: then it's enough that the app stays up.")
            {
                Line = LogText.Quote(f.Error, m), Link = link,
                Fix = f.HealthPath is not { Length: > 0 } ? null : new($"Gitberth takes the health URL away, {ThenDeploys(f)}.", [new FixStep.HealthPath(null)]),
            };
        else if (status.StartsWith('5'))
            yield return new Finding("health-error", FindingLevel.Problem, $"It answered with an error ({status})",
                $"The app runs, and its page at {path} fails: something in it went wrong while it answered.",
                "The app's own log says what went wrong. Often it's a setting or a database it needs.")
            {
                Line = LogText.Quote(f.Log.App.FirstOrDefault(l => Loud().IsMatch(l)) ?? f.Log.App.FirstOrDefault(l => Error().IsMatch(l)) ?? f.Error), Link = link,
            };
    }

    [GeneratedRegex(@"relation ""[^""]+"" does not exist|no such table|Table '[^']+' doesn't exist|PG::UndefinedTable|The table \S+ does not exist", RegexOptions.IgnoreCase)]
    private static partial Regex NoTable();

    [GeneratedRegex(@"password authentication failed for user|Access denied for user '|WRONGPASS|NOAUTH Authentication required|MongoServerError: Authentication failed|bad auth : ", RegexOptions.IgnoreCase)]
    private static partial Regex WrongPassword();

    // Nothing listens at a database's port in the app's own container.
    [GeneratedRegex("""
        ECONNREFUSED\ (?:127\.0\.0\.1|::1|localhost):(?<port>5432|3306|6379|27017)
        | (?:connection\ to\ server\ at|Failed\ to\ connect\ to)\ "?(?:localhost|127\.0\.0\.1|::1)[^\n]{0,60}?\bport\ (?<port>5432)\ failed
        | (?:localhost|127\.0\.0\.1|\[?::1\]?):(?<port>5432|3306|6379|27017)\b[^\n]{0,80}?(?:connection\ refused|refused|ECONNREFUSED|can't\ reach)
        | (?:Can't\ reach\ database\ server\ at|Failed\ to\ connect\ to|dial\ tcp|Error\ connecting\ to)\ `?(?:localhost|127\.0\.0\.1|\[::1\])`?:`?(?<port>5432|3306|6379|27017)
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Refused();

    [GeneratedRegex("""
        (?:ENOTFOUND|EAI_AGAIN)\ (?<host>[A-Za-z0-9][\w.-]*)
        | could\ not\ translate\ host\ name\ "(?<host>[^"]+)"
        | lookup\ (?<host>[A-Za-z0-9][\w.-]*)(?:\ on\ [\d.:]+)?:\ (?:no\ such\ host|server\ misbehaving)
        | Can't\ reach\ database\ server\ at\ `(?<host>(?!localhost|127\.)[A-Za-z0-9][\w.-]*)[:`]
        | (?:Unknown\ MySQL\ server\ host|getaddrinfo\ for|UnknownHostException:)\ ['"]?(?<host>[A-Za-z0-9][\w.-]*)
        | host\ not\ found\ in\ upstream\ "(?<host>[A-Za-z0-9][\w.-]*)[^"]*"\ in\ (?<file>\S+)
        | (?:Name\ or\ service\ not\ known|Name\ does\ not\ resolve)\ \((?<host>[A-Za-z0-9][\w.-]*):\d+\)
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NoHost();

    // Another service that doesn't answer, as Node.js, Go, .NET, Python and curl say it.
    [GeneratedRegex("""
        ECONNREFUSED\ (?<address>[\w.:\[\]-]+:\d+)
        | dial\ tcp\ (?<address>\S+:\d+):\ connect:\ connection\ refused
        | Connection\ refused\ \((?<address>[^()\s]+:\d+)\)
        | \[Errno\ 111\]\ Connection\ refused
        | \[Errno\ -\d\]\ (?<unknown>Name\ or\ service\ not\ known|Name\ does\ not\ resolve)
        | ConnectException:\ Connection\ refused
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NobodyListens();

    // An address the code can't read: Node.js, Python's requests, .NET and Java.
    [GeneratedRegex(@"TypeError: Invalid URL|MissingSchema: Invalid URL '(?<input>[^']*)'|UriFormatException: Invalid URI|MalformedURLException: no protocol: (?<input>\S*)")]
    private static partial Regex NoUrl();

    // What Node.js was given for one, on a line after it: input: 'shop.example'.
    [GeneratedRegex("^input: '(?<input>[^']*)'")]
    private static partial Regex UrlInput();

    [GeneratedRegex("(?:URL|URI|ENDPOINT|ORIGIN)$", RegexOptions.IgnoreCase)]
    private static partial Regex HoldsAddress();

    // A name of the internet's, maybe with a path: shop.example.com/api. Its last part is letters, so it's no IP address or file.
    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]*\.)+[a-z]{2,}(?:/\S*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex HostName();

    [GeneratedRegex("The server does not support SSL connections|server does not support SSL, but SSL was required|SSL is not enabled on the server", RegexOptions.IgnoreCase)]
    private static partial Regex NoSsl();

    // Postgres' and MySQL's.
    [GeneratedRegex("""\b(?:database "(?<name>[^"]+)" does not exist|Unknown database '(?<name>[^']+)')""")]
    private static partial Regex NoDatabase();

    // Django's, and Rails'.
    [GeneratedRegex(@"(?<django>Invalid HTTP_HOST header): '(?<host>[^']+)'|Blocked hosts?: (?<host>[^\s,]+)")]
    private static partial Regex HostRefused();

    // A port something in the container has already.
    [GeneratedRegex("""
        EADDRINUSE:\ address\ already\ in\ use\ \S*?:(?<port>\d+)\b
        | listen\ tcp\d?\ \S*?:(?<port>\d+):\ bind:\ address\ already\ in\ use
        | Connection\ in\ use:\ \('[^']*',\ (?<port>\d+)\)
        | \baddress\ (?:already\ )?in\ use(?:\ -\ bind\(2\)\ for\ "[^"]*"\ port\ (?<port>\d+))?
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex InUse();

    [GeneratedRegex(@"listen EACCES: permission denied \S*?:(?<port>\d+)|listen tcp\d? \S*?:(?<port>\d+): bind: permission denied|bind\(\) to \S*?:(?<port>\d+) failed \(13: Permission denied\)")]
    private static partial Regex PortDenied();

    // A database on the app's own machine: postgres://…@localhost:5432/shop, redis://127.0.0.1.
    [GeneratedRegex(@"^[a-z][a-z0-9+]*://(?:[^@/]*@)?(?:localhost|127\.0\.0\.1|\[::1\])(?::(?<port>\d+))?(?:/|\?|$)", RegexOptions.IgnoreCase)]
    private static partial Regex LocalDatabase();

    [GeneratedRegex(@"^(?<scheme>postgres(?:ql)?|rediss?|mysql2?|mariadb|mongodb)(?:\+\w+)?://", RegexOptions.IgnoreCase)]
    private static partial Regex DatabaseScheme();

    // Docker's words for a host port something has: Bind for 0.0.0.0:8080 failed: port is already allocated.
    [GeneratedRegex(@"Bind for \S*?:(?<port>\d+) failed: port is already allocated|listen tcp\d? \S*?:(?<port>\d+): bind: address already in use|exposing port TCP \S*?:(?<port>\d+) ->", RegexOptions.IgnoreCase)]
    private static partial Regex PortTaken();

    // How a deploy says nothing answered on the web port.
    [GeneratedRegex("didn't open port|^Health check failed for ")]
    private static partial Regex Unanswered();

    // Gitberth's own words (RailpackText.ListensElsewhere).
    [GeneratedRegex(@"It listens on (?<ports>[\d, and]+?)(?:, not \d+|(?<inside> only inside its container))")]
    private static partial Regex Elsewhere();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Numbers();

    // What a server says as it starts: listening on port 4000, http://localhost:3000, 0.0.0.0:8000.
    [GeneratedRegex("""
        (?:listening|running|started|ready|available|serving|server\ up|bound)\b[^\n]{0,60}?(?:https?://)?(?<host>localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1?\]|\*|\+):(?<port>\d{2,5})\b
        | \b(?:listening|running|started|serving)\b[^\n]{0,40}?\bport:?\ (?<port>\d{2,5})\b
        | (?:Local|Uvicorn\ running\ on|Now\ listening\ on|\*\ Running\ on):?\s+https?://(?<host>[\w.*+\[\]:-]+?):(?<port>\d{2,5})\b
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Listening();

    [GeneratedRegex(@"^Health check failed for https?://[^/\s]+(?<path>/\S*): HTTP (?<status>\d{3})$")]
    private static partial Regex HealthFailed();
}
