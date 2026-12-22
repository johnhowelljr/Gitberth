using Gitberth.Detection;
using Gitberth.Git;
using Gitberth.MoveIn.Hosts;

namespace Gitberth.MoveIn;

/// <summary>One thing the review says about whether a project comes right up: what would stop it, or what's only worth saying (a database that stays where it is).</summary>
public sealed record UpPoint(bool Stops, string Text);

/// <summary>What a .env pasted on the review did, by name only: never a value.</summary>
/// <param name="Filled">The values it filled in.</param>
/// <param name="Unknown">Names in it that no box of the list has.</param>
/// <param name="Blank">Names of boxes it has with no value.</param>
public sealed record Pasted(IReadOnlyList<string> Filled, IReadOnlyList<string> Unknown, IReadOnlyList<string> Blank);

/// <summary>
/// Whether a project comes right up once it's moved, as the review says it: the databases its apps can only reach where they
/// are (a driver that reaches only its own host, Neon Auth's users), the values its host didn't give, and the plain list at
/// the top of each project's review of what would stop it (<see cref="Points"/>). Pure: the page gives it what it read.
/// </summary>
public static class ComesUp
{
    /// <summary>Why a database must stay where it is for its apps to work: the app that ties it there, and how.</summary>
    /// <param name="Apps">Every app of the project that uses it, ticked.</param>
    /// <param name="Driver">The driver that reaches only its host, when one does.</param>
    /// <param name="NeonAuth">An app signs people in with Neon Auth, whose users live in it.</param>
    public sealed record Tie(IReadOnlyList<MoveService> Apps, MoveService App, HostDriver? Driver, bool NeonAuth)
    {
        /// <summary>The host it stays at: Neon.</summary>
        public string Host => Driver?.Host ?? "Neon";

        /// <summary>The app that signs people in with Neon Auth (<see cref="App"/> when none does).</summary>
        public string SignsIn => Apps.FirstOrDefault(UsesNeonAuth)?.Name ?? App.Name;
    }

    /// <summary>The ticked apps of the project that use the database: by its uses, or a variable that points at it.</summary>
    public static IReadOnlyList<MoveService> UsersOf(MoveProject p, MoveDatastore d) =>
        p.Services.Where(s => s.Include && (d.UsedBy.Any(u => u.ServiceKey == s.Key) || s.Variables.Any(v => v.Include && v.PointsAt == d.Key))).ToList();

    /// <summary>The app signs people in with Neon Auth (a NEON_AUTH_… variable, NEXT_PUBLIC_NEON_AUTH_URL, VITE_NEON_AUTH_URL): its users live in its Neon database.</summary>
    public static bool UsesNeonAuth(MoveService s) => s.Variables.Any(v => v.Include && v.Key.Contains("NEON_AUTH", StringComparison.Ordinal));

    /// <summary>
    /// What ties a Postgres to where it is: an app that uses it talks to it with a driver that only reaches its host
    /// (<paramref name="code"/>: each app's code, by its key, as the review read it), or signs people in with Neon Auth. Only a
    /// database at Neon is tied, or the project's one Postgres when nothing says where it is. Null when nothing ties it.
    /// </summary>
    public static Tie? TieOf(MoveProject p, MoveDatastore d, IReadOnlyDictionary<string, AppCode> code)
    {
        if (d.Kind != DatastoreKind.Postgres || !AtNeon(p, d)) return null;
        var users = UsersOf(p, d);
        var driven = users.FirstOrDefault(s => code.GetValueOrDefault(s.Key)?.Driver is not null);
        var auth = users.FirstOrDefault(UsesNeonAuth);
        if ((driven ?? auth) is not { } app) return null;
        return new Tie(users, app, driven is null ? null : code[driven.Key].Driver, auth is not null);
    }

    /// <summary>
    /// Whether Gitberth stands in for the host's own endpoint a driver reaches (Neon's HTTP and WebSocket proxy) in front of a
    /// database made here, so an app that talks to it with that driver works unchanged once its database is copied: the one
    /// switch for what the review says of such an app. Gitberth's Neon stand-in (<see cref="NeonDriverStandIn"/>) serves
    /// Neon's own driver and the ones built on it: Vercel Postgres's, Prisma's Neon adapter, Drizzle's neon-http and
    /// neon-serverless. Any other, the review warns that copying such a database stops its app working.
    /// </summary>
    public static bool StandsIn(HostDriver driver) => driver.Host == "Neon" && Served.Contains(driver.Package);

    // The drivers the Neon stand-in serves, as HostDrivers names them.
    private static readonly HashSet<string> Served = new(StringComparer.Ordinal)
    {
        "@neondatabase/serverless", "@vercel/postgres", "@prisma/adapter-neon", "drizzle-orm with @neondatabase/serverless",
    };

    /// <summary>
    /// What's said of an app whose database Gitberth stands in for when its build is its repo's own Dockerfile
    /// (<see cref="AppCode.OwnDockerfile"/>): Gitberth's own builds give a step the stand-in's CA, that one never gets it.
    /// </summary>
    public static string OwnDockerfileLine(string app) =>
        $"{app} builds with its repo's own Dockerfile, which Gitberth uses as it is: a query it makes while building (a page rendered then) can't reach the database here. Once it runs, it can.";

    // The line above for each app that talks to the database with a driver Gitberth stands in for and builds with its own
    // Dockerfile; "" for none.
    private static string OwnDockerfiles(Tie tie, IReadOnlyDictionary<string, AppCode> code) =>
        string.Concat(tie.Apps.Where(s => code.GetValueOrDefault(s.Key) is { Driver: not null, OwnDockerfile: true }).Select(s => " " + OwnDockerfileLine(s.Name)));

    /// <summary>What the review suggests for a database, and why, in a sentence: a hint beside the choice, never picked by itself.</summary>
    public sealed record Hint(DataChoice Choice, string Why);

    /// <summary>"Copy it here", "Start empty here", "Leave it where it is": a choice as the review's buttons say it.</summary>
    public static string ChoiceWords(DataChoice choice) => choice switch
    {
        DataChoice.Copy => "Copy it here",
        DataChoice.Empty => "Start empty here",
        _ => "Leave it where it is",
    };

    /// <summary>
    /// What the review suggests for a database (its host's reading, <see cref="MoveDatastore.Suggested"/>; for a Postgres an
    /// app can only reach at Neon, leaving it there), with why: shown beside the choice, which starts with none picked.
    /// </summary>
    public static Hint HintOf(MoveProject p, MoveDatastore d, IReadOnlyDictionary<string, AppCode> code)
    {
        var kind = MoveInService.KindWord(d.Kind);
        // A file store (Vercel Blob): left where it is by default; started empty here as file storage, its files never come.
        if (d.Kind == DatastoreKind.Storage)
            return new(DataChoice.Keep, d.Unreachable ?? "Its files stay where they are; its apps keep reaching them there.");
        if (d.Kind is not (DatastoreKind.Postgres or DatastoreKind.Redis or DatastoreKind.MySql or DatastoreKind.Mongo))
            return new(DataChoice.Keep, $"Gitberth doesn't make {kind} databases yet: it stays where it is.");
        // PlanetScale's serverless driver speaks HTTP to PlanetScale alone: an app that uses it can't reach a MySQL here.
        if (d.Kind == DatastoreKind.MySql && PlanetScaleUsers(p, d, code) is { Count: > 0 } planetscale)
            return new(DataChoice.Keep, $"{MoveInService.Join(planetscale)} {(planetscale.Count == 1 ? "talks" : "talk")} to it with PlanetScale's serverless driver ({HostDrivers.PlanetScaleDriver}), "
                                        + "which only reaches PlanetScale, over HTTP, never a plain MySQL: left there, it keeps working. To bring the data over, switch to mysql2 (or another MySQL driver) first.");
        if (TieOf(p, d, code) is { } tie)
        {
            var app = tie.App.Name;
            var auth = $"{tie.SignsIn} signs people in with Neon Auth, which keeps its users in this database: left at Neon, everyone can still sign in.";
            if (tie.Driver is not { } driver) return new(DataChoice.Keep, auth);
            var drivers = tie.Apps.Where(s => code.GetValueOrDefault(s.Key)?.Driver is not null).Select(s => s.Name).ToList();
            var one = drivers.Count == 1;
            var talk = $"{MoveInService.Join(drivers)} {(one ? "talks" : "talk")} to {tie.Host} with {driver.Said}";
            if (!StandsIn(driver))
                return new(DataChoice.Keep, $"{talk}, which only reaches {tie.Host}: left there, {(one ? app : "they")} {(one ? "comes" : "come")} right up. To bring the data over, " +
                                            $"switch {(one ? "it" : "them")} to the pg driver first." + (tie.NeonAuth ? " Neon Auth keeps its users there too." : ""));
            return tie.NeonAuth ? new(DataChoice.Keep, auth)
                : new(DataChoice.Copy, $"{talk}: copied here, Gitberth stands in for {tie.Host}'s endpoint, so {(one ? "it works" : "they work")} unchanged." + OwnDockerfiles(tie, code));
        }
        if (d.Kind == DatastoreKind.Redis)
            return d.Suggested == DataChoice.Keep
                ? new(DataChoice.Keep, d.Unreachable ?? "Its apps keep reaching it where it is.")
                : new(DataChoice.Empty, "A Redis here starts empty: its data isn't copied.");
        return d.Suggested switch
        {
            DataChoice.Copy when d.Url is { Length: > 0 } => new(DataChoice.Copy, $"{MovedFrom.HostName(p.Host)} gave an address Gitberth can copy its data from."),
            DataChoice.Keep => new(DataChoice.Keep, d.Unreachable ?? "Its apps keep reaching it where it is."),
            _ => new(DataChoice.Empty, $"Its data can't be copied from here{(d.Unreachable is { Length: > 0 } why ? $": {why.TrimEnd('.')}" : "")}. Start it empty, and fill it with Import data later."),
        };
    }

    /// <summary>The apps that use a MySQL database whose code talks to it with PlanetScale's serverless driver, by name.</summary>
    public static IReadOnlyList<string> PlanetScaleUsers(MoveProject p, MoveDatastore d, IReadOnlyDictionary<string, AppCode> code) =>
        UsersOf(p, d).Where(s => code.GetValueOrDefault(s.Key)?.MySqlDriver is not null).Select(s => s.Name).Distinct().ToList();

    /// <summary>
    /// The line under a tied database (<see cref="TieOf"/>) once a choice is picked: left at Neon, why it stays and how to
    /// bring it over; made here, that the app stops working (<c>Warn</c>), or with a stand-in for the driver
    /// (<see cref="StandsIn"/>) that it works unchanged. Null for a database nothing ties, or none picked yet.
    /// </summary>
    public static (string Text, bool Warn)? TieLine(MoveProject p, MoveDatastore d, IReadOnlyDictionary<string, AppCode> code)
    {
        if (TieOf(p, d, code) is not { } tie || MoveInService.ChoiceOf(d) is not { } choice) return null;
        var app = tie.App.Name;
        if (choice != DataChoice.Keep)
        {
            var made = choice == DataChoice.Copy ? "Copied" : "Made";
            if (tie.Driver is { } driver && !StandsIn(driver))
                return ($"{made} here, it stops {app} working: {driver.Said} only reaches {tie.Host}. Switch {app} to the pg driver first, or keep the database at {tie.Host}.", true);
            if (tie.NeonAuth)
                return ($"{made} here, it stops {tie.SignsIn}'s sign-ins working: Neon Auth keeps its users in the database at Neon. Keep it at Neon.", true);
            return ($"{made} here, Gitberth stands in for {tie.Host}'s endpoint, so {app} works unchanged with {tie.Driver!.Said}." + OwnDockerfiles(tie, code), false);
        }
        // Kept for a driver Gitberth stands in for, what still ties it is Neon Auth's users, when they're there.
        if (tie.Driver is { } only && !(StandsIn(only) && tie.NeonAuth))
        {
            var drivers = tie.Apps.Where(s => code.GetValueOrDefault(s.Key)?.Driver is not null).Select(s => s.Name).ToList();
            var one = drivers.Count == 1;
            var talk = $"{MoveInService.Join(drivers)} {(one ? "talks" : "talk")} to {tie.Host} with {only.Said}";
            var up = $"so {(one ? app : "they")} {(one ? "comes" : "come")} right up.";
            if (StandsIn(only))
                return ($"{talk}: the database stays at {tie.Host}, {up} Copied here, {(one ? "it" : "they")} would work unchanged too: Gitberth stands in for {tie.Host}'s endpoint.", false);
            return ($"{talk}, which only reaches {tie.Host}: the database stays at {tie.Host}, {up} To bring the data over, switch {(one ? "it" : "them")} to the pg driver first." +
                    (tie.NeonAuth ? " Neon Auth keeps its users there too." : ""), false);
        }
        return ($"{tie.SignsIn} signs people in with Neon Auth, which keeps its users in this database: it stays at Neon, so {tie.SignsIn} comes right up and everyone can still sign in.", false);
    }

    // At Neon: its address, or a value of an app's that holds a part of it, names a host of Neon's; or it's the project's
    // only Postgres and nothing says where it is.
    private static bool AtNeon(MoveProject p, MoveDatastore d)
    {
        var values = new List<string?> { d.Url };
        foreach (var s in p.Services)
            values.AddRange(s.Variables.Where(v => v.PointsAt == d.Key || d.UsedBy.Any(u => u.ServiceKey == s.Key && u.Variable == v.Key)).Select(v => v.Value));
        var hosts = values.Select(MoveVariables.HostIn).OfType<string>().ToList();
        if (hosts.Any(h => h == "neon.tech" || h.EndsWith(".neon.tech", StringComparison.Ordinal))) return true;
        return hosts.Count == 0 && p.Datastores.Count(x => x.Kind == DatastoreKind.Postgres) == 1;
    }

    // ---- values the host didn't give ----

    /// <summary>
    /// A box on the review to fill in: the host never gave its value, it's brought over, and no database made here gives it
    /// (<paramref name="s"/>: the app it's of; null for a shared one).
    /// </summary>
    public static bool Fillable(MoveProject p, MoveService? s, MoveVariable v) => v.Include && v.Unreadable && !MoveInService.BoundToMovedStore(p, s, v);

    /// <summary>A box still empty: the app goes without the value unless it's typed.</summary>
    public static bool Missing(MoveProject p, MoveService? s, MoveVariable v) => Fillable(p, s, v) && v.Value is not { Length: > 0 };

    /// <summary>
    /// A .env pasted on the review (KEY=value lines, `export`, quotes and comments as <see cref="DotEnv"/> reads them): every
    /// box of <paramref name="boxes"/> named in it gets its value, the last one when a name is there twice. What it did, by
    /// name only.
    /// </summary>
    public static Pasted Paste(IReadOnlyList<MoveVariable> boxes, string text)
    {
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (key, value) in DotEnv.Parse(text))
        {
            if (!given.ContainsKey(key)) order.Add(key);
            given[key] = value;
        }
        var filled = new List<string>();
        var unknown = new List<string>();
        var blank = new List<string>();
        foreach (var key in order)
        {
            var named = boxes.Where(v => v.Key == key).ToList();
            if (named.Count == 0) unknown.Add(key);
            else if (given[key].Length == 0) blank.Add(key);
            else
            {
                foreach (var v in named) v.Value = given[key];
                filled.Add(key);
            }
        }
        return new Pasted(filled, unknown, blank);
    }

    /// <summary>"3 values Vercel didn't give", "1 value the repo's files leave out".</summary>
    public static string NotGiven(HostKind host, int count) =>
        $"{MoveInService.Count(count, "value")} {(host == HostKind.Repo ? "the repo's files leave out" : $"{MovedFrom.HostName(host)} didn't give")}";

    /// <summary>The line above a list's boxes still empty: "2 values Vercel didn't give: SESSION_SECRET and MAIL_TOKEN. Type each, or paste a .env."</summary>
    public static string NotGivenLine(HostKind host, IReadOnlyList<string> keys) =>
        $"{NotGiven(host, keys.Count)}: {MoveInService.Join(keys)}. Type {(keys.Count == 1 ? "it" : "each")}, or paste a .env.";

    /// <summary>
    /// Why a value is still missing, as the review says it once under the missing values' line: its note, without the
    /// "type it here" ending the line already says; null for none, and for Vercel's plain Sensitive note, which the line
    /// itself says (a read that didn't run gives a note of its own, with the reason).
    /// </summary>
    public static string? WhyMissing(string? note)
    {
        if (string.IsNullOrWhiteSpace(note) || note.StartsWith("Vercel never shows this value again (it's Sensitive)", StringComparison.Ordinal)) return null;
        foreach (var end in new[] { ": type it here, or leave it out.", " Type it here, or leave it out.", ": type it, or leave it out.", ": type it here." })
            if (note.EndsWith(end, StringComparison.Ordinal)) return note[..^end.Length] + ".";
        return note;
    }

    /// <summary>The same line once every box is filled.</summary>
    public static string AllGiven(HostKind host) =>
        $"Every value {(host == HostKind.Repo ? "the repo's files leave out" : $"{MovedFrom.HostName(host)} didn't give")} is filled in.";

    /// <summary>What a paste did, by name: "Filled in SESSION_SECRET. MAIL_TOKEN is empty in it. Not used, as no value here is missing by that name: DEBUG."</summary>
    public static string PastedLine(Pasted done)
    {
        var said = new List<string> { done.Filled.Count == 0 ? "Nothing in it fills a value here." : $"Filled in {MoveInService.Join(done.Filled)}." };
        if (done.Blank.Count > 0) said.Add($"{MoveInService.Join(done.Blank)} {(done.Blank.Count == 1 ? "is" : "are")} empty in it.");
        if (done.Unknown.Count > 0)
            said.Add($"Not used, as no value here is missing by {(done.Unknown.Count == 1 ? "that name" : "those names")}: {MoveInService.Join(done.Unknown)}.");
        return string.Join(" ", said);
    }

    // ---- the list at the top of a project's review ----

    /// <summary>
    /// What would stop the project coming right up, then what's only worth saying, in plain words: an app with no repository
    /// yet, a repository Gitberth can't read yet (<paramref name="unreadable"/>), values still missing (by name), volumes that
    /// start empty, a database whose choice isn't picked yet or that has nowhere to go yet, a database made here that its app
    /// can't reach, one that starts without its data; and the databases that stay where they are (at Neon, or a MySQL, MongoDB
    /// or Redis), a new, empty Redis, and the names set in more than one place, with which value wins (<paramref name="repos"/>:
    /// every repo as read, with its own variables). Empty: everything it needs comes over.
    /// </summary>
    public static IReadOnlyList<UpPoint> Points(MoveProject p, IReadOnlyDictionary<string, AppCode> code, IReadOnlyList<RepoAccess> unreadable,
        IReadOnlyList<RepoAccess>? repos = null)
    {
        var points = new List<UpPoint>();
        var apps = p.Services.Where(s => s.Include).ToList();
        var several = apps.Count > 1;
        string Of(MoveService s) => several ? $" of {s.Name}" : "";
        var cant = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in apps)
        {
            if (s.Code.NeedsRepo && s.Role != ServiceRole.Cron) points.Add(new(true, $"{s.Name} has no repository yet: give it one below."));
            else if (s.Role != ServiceRole.Cron && MoveInService.RepoKey(s.Code.RepoUrl) is { } key
                     && unreadable.FirstOrDefault(r => MoveInService.RepoKey(r.Url) == key) is { } read && cant.Add(read.Name))
                points.Add(new(true, $"Gitberth can't read {read.Name} yet: give it access above."));
            if (s.Variables.Where(v => Missing(p, s, v)).Select(v => v.Key).Distinct().ToList() is { Count: > 0 } missing)
                points.Add(new(true, MissingLine(p.Host, missing, Of(s))));
            if (s.Role != ServiceRole.Cron && s.Volumes.Count > 0)
            {
                var one = s.Volumes.Count == 1;
                points.Add(new(true, $"{s.Name}'s {MoveInService.Join(s.Volumes.Select(v => v.MountPath).ToList())} start{(one ? "s" : "")} empty: copy {(one ? "its" : "their")} files in once it's made."));
            }
        }
        if (p.Shared.Where(v => Missing(p, null, v)).Select(v => v.Key).Distinct().ToList() is { Count: > 0 } shared)
            points.Add(new(true, MissingLine(p.Host, shared, " (shared)")));

        foreach (var d in p.Datastores)
        {
            var users = UsersOf(p, d);
            if (users.Count == 0) continue;
            // Nothing is picked for it until the owner picks: what's still to pick stops the move.
            if (MoveInService.ChoiceOf(d) is not { } choice)
            {
                points.Add(new(true, $"Pick what happens to {d.Name}."));
                continue;
            }
            var names = MoveInService.Join(users.Select(s => s.Name).ToList());
            var reach = users.Count == 1 ? "reaches" : "reach";
            var kind = MoveInService.KindWord(d.Kind);
            var makes = choice is DataChoice.Copy or DataChoice.Empty;
            if (MoveInService.NeedsServer(d) && d.Server is null) points.Add(new(true, $"Pick where {d.Name} goes."));
            var tie = TieOf(p, d, code);
            if (tie is not null && makes && TieLine(p, d, code) is { Warn: true })
                points.Add(new(true, tie.Driver is { } driver && !StandsIn(driver)
                    ? $"{d.Name} would be made here, where {tie.App.Name} can't reach it: {driver.Said} only reaches {tie.Host}. Keep it at {tie.Host}."
                    : $"{d.Name} would be made here, and {tie.SignsIn}'s sign-ins stop working: Neon Auth keeps its users at Neon. Keep it at Neon."));
            else if (makes && d.Kind == DatastoreKind.MySql && PlanetScaleUsers(p, d, code) is { Count: > 0 } planetscale)
                points.Add(new(true, $"{d.Name} would be made here, where {MoveInService.Join(planetscale)} can't reach it: PlanetScale's serverless driver "
                                     + $"({HostDrivers.PlanetScaleDriver}) only reaches PlanetScale. Keep it there, or switch to mysql2 first."));
            else if (!makes)
                points.Add(new(false, d.Kind is DatastoreKind.Postgres
                    ? $"{d.Name} stays {(tie is not null ? "at Neon" : "where it is")}: {names} {reach} it over the internet, as now."
                    : $"{d.Name} ({kind}) stays where it is: {names} {reach} it over the internet, as now."));
            else if (d.Kind == DatastoreKind.Storage)
                points.Add(new(true, $"{d.Name} starts as empty file storage here (an S3 bucket of its own): its files stay on {MovedFrom.HostName(p.Host)}, and {names} must talk to S3 (S3_ENDPOINT, S3_BUCKET…) instead of its API."));
            else if (d.Kind == DatastoreKind.Redis)
                points.Add(new(false, d.UsedBy.Any(u => MoveInService.SetFromRedis(d, u.Variable))
                    ? $"{d.Name} starts as a new, empty Redis: Gitberth sets KV_REST_API_URL and its tokens from it, so @vercel/kv and @upstash/redis work unchanged. The data at Upstash isn't copied."
                    : $"{d.Name} starts as a new, empty Redis."));
            else if (choice == DataChoice.Empty)
                points.Add(new(true, $"{d.Name} starts empty: {names} {(users.Count == 1 ? "comes" : "come")} up without its data."));
            else if (d.Url is not { Length: > 0 })
                points.Add(new(true, $"{d.Name} starts empty: {(d.Unreachable ?? $"{MovedFrom.HostName(p.Host)} gave no address to copy it from").TrimEnd('.')}."));
        }
        if (Overridden(p, repos ?? []) is { } overridden) points.Add(new(false, overridden));
        return points;
    }

    // ---- the variables an app gets, and which value of a name wins ----

    /// <summary>
    /// The rule a deploy picks a variable's value by when a name is set in more than one place, as the review says it: a
    /// database made here (Gitberth's own variable of it), then the app's own values, then shared variables, then the repo's
    /// variables on its Git host. A scoped value (Production, Previews) wins over one for every deploy within each.
    /// </summary>
    public const string Rule = "a database made here first, then the app's own values, then shared variables, then the repo's variables";

    /// <summary>
    /// The names a ticked app gets from the move as its own: its variables that come over (with a value, or the new database's
    /// address), the variable Gitberth sets from each database made here that it gets, and the parts of one its host listed
    /// without a variable of the app's.
    /// </summary>
    public static IReadOnlySet<string> OwnNames(MoveProject p, MoveService s)
    {
        var names = s.Variables.Where(v => MoveInService.Usable(v) || v.Include && MoveInService.BoundToMovedStore(p, s, v)).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        var apps = p.Services.Where(o => o.Include && o.Role != ServiceRole.Cron).ToList();
        foreach (var d in p.Datastores.Where(d => MoveInService.ChoiceOf(d) is DataChoice.Copy or DataChoice.Empty))
        {
            if (MoveInService.GitberthVariable(p, apps, d) is { } own && own.Owner == s) names.Add(own.Variable);
            names.UnionWith(d.UsedBy.Where(u => u.ServiceKey == s.Key && s.Variables.All(v => v.Key != u.Variable)).Select(u => u.Variable));
        }
        return names;
    }

    /// <summary>The shared variables a ticked app takes from the move (Settings › Shared variables), by name.</summary>
    public static IReadOnlySet<string> SharedNames(MoveProject p, MoveService s) =>
        p.Shared.Where(v => MoveInService.Shares(p, v) && (v.UsedBy.Count == 0 || v.UsedBy.Contains(s.Key))).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>"inkwell gets 42 variables.": how many names an app gets from the move, its own and the shared ones it takes.</summary>
    public static string CountLine(MoveProject p, MoveService s)
    {
        var own = OwnNames(p, s);
        var all = own.Union(SharedNames(p, s)).Count();
        var shared = all - own.Count;
        return $"{s.Name} gets {MoveInService.Count(all, "variable")}{(shared > 0 ? $", {shared.ToString(System.Globalization.CultureInfo.InvariantCulture)} of them shared" : "")}, in the scopes {(all == 1 ? "it" : "they")} had, beside Gitberth's own (PORT and the rest).";
    }

    /// <summary>
    /// One line when a name a ticked app gets is set in more than one place (a shared variable too, the repo's variables on its
    /// Git host too, as <paramref name="repos"/> read them): each app still gets one value of each name, by <see cref="Rule"/>,
    /// which the line says. Null when no name is.
    /// </summary>
    public static string? Overridden(MoveProject p, IReadOnlyList<RepoAccess> repos)
    {
        var said = new List<string>();
        foreach (var s in p.Services.Where(s => s.Include && s.Role != ServiceRole.Cron))
        {
            var own = OwnNames(p, s);
            var shared = SharedNames(p, s);
            if (own.Where(shared.Contains).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } both)
                said.Add($"{MoveInService.Join(both)} of {s.Name} {(both.Count == 1 ? "is a shared variable" : "are shared variables")} too, and {s.Name}'s own {(both.Count == 1 ? "value wins" : "values win")}");
            if (MoveInService.RepoKey(s.Code.RepoUrl) is { } key && repos.FirstOrDefault(r => MoveInService.RepoKey(r.Url) == key) is { Variables.Count: > 0 } repo
                && own.Union(shared).Where(n => repo.Variables.Contains(n, StringComparer.Ordinal)).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } inRepo)
                said.Add($"{MoveInService.Join(inRepo)} of {s.Name} {(inRepo.Count == 1 ? "is" : "are")} in {RepoWords(repo.Host)} too, and the {(inRepo.Count == 1 ? "value moved in wins" : "values moved in win")}");
        }
        return said.Count == 0 ? null : $"{string.Join("; ", said)}. Each app gets one value of each name, by Gitberth's rule: {Rule}.";
    }

    // Where a repo's own variables are kept, as the review says it.
    private static string RepoWords(GitHost? host) => host switch
    {
        GitHost.GitLab => "the project's GitLab CI/CD variables",
        GitHost.Bitbucket => "the repo's Bitbucket repository variables",
        GitHost.Gitea => "the repo's Actions variables",
        _ => "the repo's GitHub variables",
    };

    // ---- where a database goes, and what its variables get ----

    /// <summary>
    /// What the move does with the variables of a database made here, under it once its choice is picked: the variable
    /// Gitberth sets from it at every deploy (its own, over any other value of the name), and every other that held its
    /// address or a part of it, which gets the new one's. Null when none is made, or no ticked app uses it.
    /// </summary>
    public static string? VariablesLine(MoveProject p, MoveDatastore d)
    {
        if (MoveInService.ChoiceOf(d) is not (DataChoice.Copy or DataChoice.Empty)) return null;
        var apps = p.Services.Where(s => s.Include && s.Role != ServiceRole.Cron).ToList();
        if (MoveInService.GitberthVariable(p, apps, d) is not { } own) return null;
        if (d.Kind == DatastoreKind.Storage)
        {
            // The file store's own variables the apps had (BLOB_READ_WRITE_TOKEN): not set here. Netlify Blobs has none.
            var theirs = d.UsedBy.Select(u => u.Variable).Distinct().Where(n => apps.Any(s => s.Variables.Any(v => v.Key == n))).ToList();
            return $"Gitberth sets S3's variables of {own.Owner.Name} (S3_ENDPOINT, S3_BUCKET, S3_ACCESS_KEY_ID, S3_SECRET_ACCESS_KEY and the AWS SDK's) from its new file storage at every deploy"
                   + (theirs.Count == 0 ? "." : $"; {MoveInService.Join(theirs)} {(theirs.Count == 1 ? "isn't" : "aren't")} set here.");
        }
        var others = MoveInService.Users(p, apps, d).Where(u => !(u.Service == own.Owner && u.Variable == own.Variable)).GroupBy(u => u.Service)
            .Select(g => $"{MoveInService.Join(g.Select(u => u.Variable).Distinct().ToList())} of {g.Key.Name}").ToList();
        var what = d.Kind == DatastoreKind.Redis ? "the new Redis" : "the new database";
        return $"Gitberth sets {own.Variable} of {own.Owner.Name} from {what} at every deploy" + (others.Count > 0 ? $"; {MoveInService.Join(others)} get its address too, in every scope they had." : ".")
               + (d.Kind == DatastoreKind.Postgres ? " Each URL keeps its own options, without the old host's TLS: Gitberth's network has none." : "");
    }

    /// <summary>
    /// What a variable of the review gets from a database made here, on its row: Gitberth's own variable of it ("Gitberth sets
    /// it from the new database at every deploy."), or one that held its address or a part of it ("Gets the new database's
    /// host."). Null for one no database made here gives (s: the app it's of; null for a shared one).
    /// </summary>
    public static string? FromNewDatabase(MoveProject p, MoveService? s, MoveVariable v)
    {
        if (!v.Include) return null;
        foreach (var d in p.Datastores.Where(d => MoveInService.ChoiceOf(d) is DataChoice.Copy or DataChoice.Empty && MoveInService.PointsAtStore(p, s, v, d)))
        {
            if (d.Kind == DatastoreKind.Storage) return $"Not set here: {d.Name}'s files stay where they are, and the app gets its new file storage's S3 variables instead.";
            var what = d.Kind == DatastoreKind.Redis ? "the new Redis" : "the new database";
            if (s is null) return $"Not shared: each app that used it gets {what}'s address as its own.";
            var apps = p.Services.Where(o => o.Include && o.Role != ServiceRole.Cron).ToList();
            if (MoveInService.GitberthVariable(p, apps, d) is { } own && own.Owner == s && own.Variable == v.Key)
                return $"Gitberth sets it from {what} at every deploy.";
            var part = d.UsedBy.FirstOrDefault(u => u.ServiceKey == s.Key && u.Variable == v.Key)?.Part ?? DatastorePart.Url;
            return $"Gets {what}'s {PartWords(part)}.";
        }
        return null;
    }

    // "address", "host", "port", "user", "password", "database name".
    private static string PartWords(DatastorePart part) => part switch
    {
        DatastorePart.Host => "host",
        DatastorePart.Port => "port",
        DatastorePart.User => "user",
        DatastorePart.Password => "password",
        DatastorePart.Database => "database name",
        _ => "address",
    };

    /// <summary>
    /// The warning under a Postgres to copy when the server picked for it is an older major version than the database itself
    /// ("neondb is Postgres 17; postgres is 15: the copy may fail. Pick another, or a new server."): pg_dump there can't read a
    /// newer one. Null when it isn't, or either version isn't known.
    /// </summary>
    public static string? VersionWarning(MoveDatastore d, IReadOnlyList<MoveServer> servers)
    {
        if (d.Kind != DatastoreKind.Postgres || MoveInService.ChoiceOf(d) != DataChoice.Copy || d.Server is null || Major(d.Version) is not { } source) return null;
        if (d.Server == MoveDatastore.NewServer)
            return NewServerMajor < source ? $"{d.Name} is Postgres {MajorText(source)}; a new server is {MajorText(NewServerMajor)}: the copy may fail." : null;
        if (servers.FirstOrDefault(s => s.Container == d.Server) is not { } server) return null;
        var major = server.Version >= 100000 ? server.Version / 10000 * 100 : server.Version / 100;
        return major < source ? $"{d.Name} is Postgres {MajorText(source)}; {server.Container} is {MajorText(major)}: the copy may fail. Pick another, or a new server." : null;
    }

    // A new server's major version, as its image's tag says it (postgres:18), as Major gives it.
    private static int NewServerMajor => Major(Databases.DatabaseServers.ServerImage.Split(':')[^1]) ?? 1800;

    // A version as written ("17", "16.4", "9.6.24") as a major's key: 17 → 1700, 9.6 → 906; null for none.
    internal static int? Major(string? version)
    {
        var parts = (version ?? "").Trim().Split('.');
        if (!int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var major) || major <= 0) return null;
        if (major >= 10) return major * 100;
        return parts.Length > 1 && int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minor) ? major * 100 + minor : major * 100;
    }

    private static string MajorText(int key) => key % 100 == 0 || key >= 1000
        ? (key / 100).ToString(System.Globalization.CultureInfo.InvariantCulture)
        : $"{(key / 100).ToString(System.Globalization.CultureInfo.InvariantCulture)}.{(key % 100).ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    // "SESSION_SECRET and MAIL_TOKEN of inkwell have no value yet: Vercel didn't give them. Type them below, or paste a .env."
    private static string MissingLine(HostKind host, IReadOnlyList<string> keys, string of)
    {
        var one = keys.Count == 1;
        var why = host == HostKind.Repo ? $"the repo's files leave {(one ? "it" : "them")} out" : $"{MovedFrom.HostName(host)} didn't give {(one ? "it" : "them")}";
        return $"{MoveInService.Join(keys)}{of} {(one ? "has" : "have")} no value yet: {why}. Type {(one ? "it" : "them")} below, or paste a .env.";
    }
}
