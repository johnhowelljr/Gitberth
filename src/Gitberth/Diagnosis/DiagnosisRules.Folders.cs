using System.Text.RegularExpressions;
using Gitberth.Apps;

namespace Gitberth.Diagnosis;

// Files: a folder the app can't write to, a volume that isn't its user's, and data that goes with the container.
public static partial class DiagnosisRules
{
    private static IEnumerable<Finding> OfFolders(DiagnosisFacts f)
    {
        var denied = new List<(string Path, string Line)>();
        var readOnly = false;
        foreach (var line in f.Log.App)
        {
            var m = Denied().Match(line);
            if (!m.Success) m = NotExecutable().Match(line);
            if (!m.Success || (Of(m, "path") is { Length: > 0 } said ? said : ShellWrote(f, m)) is not { } at) continue;
            var path = Folders.Clean(at);
            if (f.MountOf(path) is { } mount) yield return OfMount(f, path, mount, LogText.Quote(line, m), readOnly: m.Groups["ro"].Success);
            else denied.Add((path, LogText.Quote(line, m)));
            readOnly |= m.Groups["ro"].Success;
        }
        if (denied.Count > 0)
        {
            yield return NoVolume(f, denied, readOnly && f.Settings.ReadOnlyRootfs);
            yield break;
        }
        // SQLite says that it can't, not where: the settings do.
        if (First(f.Log.App, SqliteShut()) is not { } shut) yield break;
        var files = PathsOf(f).Where(p => p.Sqlite).ToList();
        if (files.FirstOrDefault(p => f.MountOf(p.Path) is not null) is { Path: { } kept }) yield return OfMount(f, kept, f.MountOf(kept)!, LogText.Quote(shut.Line, shut.Match), readOnly: false);
        else if (files.Count > 0) yield return NoVolume(f, [(files[0].Path, LogText.Quote(shut.Line, shut.Match))]);
        else
            yield return new Finding("folder:sqlite", FindingLevel.Problem, "It can't open its database file",
                "SQLite couldn't open or make its file: the folder it's in isn't there, or the program isn't allowed to write in it.",
                "Point the setting that names the file at a folder of its own, like /data/app.db, and add a volume at /data (Settings › Volumes). The volume also keeps the file across deploys.")
            {
                Line = LogText.Quote(shut.Line, shut.Match), Link = new("Volumes", f.Page("settings#sec-volumes")),
            };
    }

    // The folder is in the container itself: a volume there is what's missing, if one can go there.
    /// <param name="sealedOff">Read-only root is on, so it can't write anywhere but on its mounts.</param>
    private static Finding NoVolume(DiagnosisFacts f, IReadOnlyList<(string Path, string Line)> denied, bool sealedOff = false)
    {
        var (path, line) = denied[0];
        var link = new FindingLink("Volumes", f.Page("settings#sec-volumes"));
        // What the settings keep beside it goes on the same volume: the next deploy would stop at that one otherwise.
        var first = "/" + path.Split('/')[1];
        var beside = PathsOf(f).Where(p => Folders.Within(p.Path, first) && f.MountOf(p.Path) is null).ToList();
        var folders = Folders.ForVolumes(Folders.Of(path), denied.Skip(1).Select(d => Folders.Of(d.Path)).Concat(beside.Select(p => Folders.Of(p.Path))));
        if (folders.Count > 0)
        {
            var volumes = NewVolumes(f, folders);
            var named = beside.Select(p => p.Key).Distinct(StringComparer.Ordinal).ToList();
            var there = Join(folders);
            return new Finding("folder:" + folders[0], FindingLevel.Problem, $"It can't write to {there}",
                (named.Count > 0 ? $"Its settings keep files there ({Join(named)}), but " : "") + $"{f.Name} has no volume at {there}, and "
                    + (sealedOff ? "the rest of its container is read-only (Read-only root is on)." : "its program isn't allowed to write there inside the container."),
                $"Add a volume at {there} (Settings › Volumes) and {DeployAgain(f)}. A volume also keeps the files {(f.Deploys ? "from one deploy to the next" : "when its container is made again")}.")
            {
                Line = line, Link = link, Fix = new($"{AddsVolumes(f, volumes)}, {ThenDeploys(f)}.", [.. volumes]),
            };
        }
        if (sealedOff)
            return new Finding("readonly:/", FindingLevel.Problem, "Its container is read-only",
                $"It tries to write {path}, and Read-only root is on for it: it can only write where it has a volume.",
                "Turn Read-only root off (Settings › Advanced), or have it write to a folder of its own, like /data, and add a volume there.")
            {
                Line = line, Link = new("Advanced", f.Page("settings#sec-advanced")),
                Fix = new($"Gitberth turns Read-only root off, {ThenDeploys(f)}.", [new FixStep.WritableRoot()]),
            };
        // Next to its own code: the file gets a folder of its own, when a setting says where it goes.
        if (Folders.IsCode(Folders.Of(path)))
        {
            var file = Folders.LooksLikeFile(path) ? Folders.Name(path) : null;
            var setting = file is null ? null : f.Env.Select(e => new FixStep.Variable(e.Key, Moved(e.Value, path, file) ?? "", e.BuildTime)).FirstOrDefault(v => v.Value.Length > 0);
            var data = NewVolumes(f, ["/data"]);
            var top = Folders.Of(path) == "/";
            return new Finding("folder:" + Folders.Of(path), FindingLevel.Problem, top ? "It can't write at the top of its container" : "It can't write next to its own code",
                $"It tries to write {path}. {(top ? "Only root may write there" : "That folder has the app's code, and the program isn't allowed to change it")}. "
                    + $"What it wrote there would be gone {(f.Deploys ? "with the next deploy" : "when its container is made again")} anyway.",
                $"Point the setting that names the file at a folder of its own, like /data/{file ?? "files"}, and add a volume at /data (Settings › Volumes).")
            {
                Line = line, Link = link,
                Fix = setting is null ? null
                    : new($"{AddsVolumes(f, data)}, points {setting.Key} at /data/{file}, {ThenDeploys(f)}.", [.. data, setting]),
            };
        }
        return new Finding("folder:" + Folders.Of(path), FindingLevel.Problem, $"It can't write to {path}",
            "That's a folder of the image's own, and the program runs as a user that isn't allowed to change it.",
            "Run it as root (Settings › Command and advanced › User: 0), or use a version of the image that's made to run without root.")
        {
            Line = line, Link = new("Settings", f.Page("settings")),
        };
    }

    // The folder is on a mount, and it still can't: read-only, or another user's.
    private static Finding OfMount(DiagnosisFacts f, string path, MountSetting mount, string line, bool readOnly)
    {
        var link = new FindingLink("Volumes", f.Page("settings#sec-volumes"));
        if (f.MountedSince(mount.Target))
        {
            var (what, how) = PutRightSince(f, "It had no volume there. It has one now");
            return new Finding("folder:" + mount.Target, FindingLevel.Problem, $"It couldn't write to {mount.Target}", what, how) { Line = line, Link = link, Fix = Again(f) };
        }
        if (readOnly || mount.ReadOnly)
            return new Finding("readonly:" + mount.Target, FindingLevel.Problem, $"What's mounted at {mount.Target} is read-only",
                $"It tries to write {path}, and the {(mount.Kind == MountKind.Bind ? "server's folder" : "volume")} at {mount.Target} is mounted read-only.",
                $"Turn Read-only off for it (Settings › Volumes) and {DeployAgain(f)}.")
            {
                Line = line, Link = link,
                Fix = new($"Gitberth turns Read-only off for {mount.Target}, {ThenDeploys(f)}.", [new FixStep.Writable(mount.Target)]),
            };
        if (mount.Kind == MountKind.Bind)
            return new Finding("folder:" + mount.Target, FindingLevel.Problem, $"It can't write to the server's folder {mount.Source}",
                $"{mount.Source} on the server is mounted at {mount.Target}, and it belongs to another user than the one the program runs as.",
                $"On the server, give the folder to that user (sudo chown -R <user's number> {mount.Source}), or use a volume of Gitberth's instead of a folder of the server's.")
            {
                Line = line, Link = link,
            };
        return new Finding("volume:" + mount.Target, FindingLevel.Problem, $"It can't write to its volume at {mount.Target}",
            "The volume's files belong to another user than the one the program runs as.",
            "Give the volume's files to the program's user (chown), or run the program as root (Settings › User: 0).")
        {
            Line = line, Link = link,
            Fix = f.OnServer ? null : new($"Gitberth gives the volume and what's in it to the user {f.Name} runs as, {ThenDeploys(f)}.", [new FixStep.OwnVolume(mount.Target)]),
        };
    }

    // What the running app wrote into its own container, that a deploy throws away: a database file, or a folder its settings
    // name for its files.
    private static IEnumerable<Finding> OfUnkeptData(DiagnosisFacts f)
    {
        if (f.Failed || f.Written.Count == 0) yield break;
        var named = PathsOf(f).Where(p => p.Sqlite || KeepsFiles().IsMatch(p.Key)).Select(p => Folders.Of(p.Path)).ToList();
        var files = f.Written.Where(w => f.MountOf(w) is null && (DatabaseFile().IsMatch(w) || named.Any(n => w != n && Folders.Within(w, n)))).ToList();
        var folders = files.Where(w => DatabaseFile().IsMatch(w)).Select(Folders.Parent)
            .Concat(named.Where(n => files.Any(w => Folders.Within(w, n)))).Where(Folders.CanBeVolume).ToList();
        if (folders.Count > 0)
        {
            var at = Folders.ForVolumes(folders[0], folders.Skip(1));
            var volumes = NewVolumes(f, at);
            yield return new Finding("data:" + at[0], FindingLevel.Advice, f.Deploys ? "Its data is lost with every deploy" : "Its data is lost when its container is made again",
                $"It keeps files in {Join(at)}, inside its container: every {(f.Deploys ? "deploy" : "update or change of its settings")} makes a new container, and what was in the old one is gone.",
                $"Add a volume at {Join(at)} (Settings › Volumes): it outlives the container."
                    + (f.Deploys ? "" : " That makes the container again too, so save its files first and put them back after (the Files tab downloads and uploads them)."))
            {
                Line = files[0], Link = new("Volumes", f.Page("settings#sec-volumes")),
                // Only a deploy copies them over as it swaps the containers.
                Fix = !f.Deploys ? null : new($"{AddsVolumes(f, volumes)}, {ThenDeploys(f)}. "
                    + "What's there now is copied into it as the new version takes over.", [.. volumes]),
            };
        }
        else if (files.FirstOrDefault(w => DatabaseFile().IsMatch(w)) is { } file)
            yield return new Finding("data:" + file, FindingLevel.Advice, f.Deploys ? "Its database is lost with every deploy" : "Its database is lost when its container is made again",
                $"It keeps its database in {file}, next to its own code inside the container: every {(f.Deploys ? "deploy" : "update or change of its settings")} makes a new container, and the file in the old one is gone.",
                $"Point the setting that names the file at a folder of its own, like /data/{Folders.Name(file)}, and add a volume at /data (Settings › Volumes). Copy the file first if you need what's in it (the Files tab downloads it).")
            {
                Line = file, Link = new("Volumes", f.Page("settings#sec-volumes")),
            };
    }

    /// <summary>The folders and database files its variables name, as absolute paths in the container.</summary>
    internal static IEnumerable<(string Key, string Path, bool Sqlite)> PathsOf(DiagnosisFacts f)
    {
        foreach (var e in f.Env)
            if (DataPath().Match(e.Value) is { Success: true } m)
                yield return (e.Key, Folders.Clean(m.Groups["path"].Value), m.Groups["sqlite"].Success || DatabaseFile().IsMatch(m.Groups["path"].Value));
    }

    // "Gitberth adds the volume data at /data". A container's own volume is called after it, so its name isn't said.
    private static string AddsVolumes(DiagnosisFacts f, IReadOnlyList<FixStep.Volume> volumes)
    {
        var many = volumes.Count > 1;
        return f.Deploys ? $"Gitberth adds the {(many ? "volumes" : "volume")} {Join(volumes.Select(v => $"{v.Name} at {v.Target}").ToList())}"
            : $"Gitberth adds {(many ? "volumes" : "a volume")} at {Join(volumes.Select(v => v.Target).ToList())}";
    }

    private static List<FixStep.Volume> NewVolumes(DiagnosisFacts f, IReadOnlyList<string> folders)
    {
        var taken = f.Settings.Mounts.Where(m => m.Kind == MountKind.Volume).SelectMany(m => new[] { m.Source, f.ShortName(m.Source) }).ToHashSet(StringComparer.Ordinal);
        var result = new List<FixStep.Volume>();
        foreach (var folder in folders)
        {
            var name = Folders.VolumeName(folder, taken);
            taken.Add(name);
            result.Add(new(name, folder));
        }
        return result;
    }

    // The setting's value with its file moved to /data: it names it by its whole path, or by its name alone ("Data
    // Source=app.db", "file:./app.db"). Null when it doesn't.
    private static string? Moved(string value, string path, string file)
    {
        if (value.Contains(path, StringComparison.Ordinal)) return value.Replace(path, "/data/" + file, StringComparison.Ordinal);
        foreach (Match m in FileInValue().Matches(value))
            if (m.Groups["file"].Value == file) return value[..m.Groups["whole"].Index] + "/data/" + file + value[(m.Groups["whole"].Index + m.Groups["whole"].Length)..];
        return null;
    }

    // How each language says that a write was refused, with the path: .NET, Node, Python, Go, a shell, Java, PHP and Ruby; then
    // nginx, Postgres, and tools like touch.
    [GeneratedRegex("""
        Access\ to\ the\ path\ '(?<path>/[^']*)'\ is\ denied
        | (?:EACCES:\ permission\ denied|(?<ro>EROFS:\ read-only\ file\ system)),\ \w+\ '(?<path>/[^']+)'
        | \[Errno\ (?:13|(?<ro>30))\]\ [^:]+:\ '(?<path>/[^']+)'
        | \b(?:open|mkdir|create|unlink|rename)\ (?<path>/[^\s:]+):\ (?:permission\ denied|(?<ro>read-only\ file\ system))
        | (?:can't|cannot)\ (?:create|open|touch)(?:\ directory|(?:\ regular)?\ file)?\ ['‘"]?(?<path>/[^'’":]+)['’"]?:\ (?:permission\ denied|(?<ro>read-only\ file\ system))
        | AccessDeniedException:\ (?<path>/\S+)
        | FileNotFoundException:\ (?<path>/[^\s:(]+)\ \(Permission\ denied\)
        | \((?<path>/[^)\s]+)\):\ failed\ to\ open\ stream:\ permission\ denied
        | Permission\ denied\ @\ \w+\ -\ (?<path>/\S+)
        | \b(?:mkdir|open)\(\)\ "(?<path>/[^"]+)"\ failed\ \((?:13:|(?<ro>30:))
        | could\ not\ (?:access|create|change\ permissions\ of)\ directory\ "(?<path>/[^"]+)":\ (?:permission\ denied|operation\ not\ permitted)
        | ^(?!\S*sh:)[\w./-]+:\ (?<path>/[^\s:]+):\ (?:permission\ denied|(?<ro>read-only\ file\ system))$
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Denied();

    [GeneratedRegex("unable to open database file|SQLITE_CANTOPEN|SQLITE_READONLY|attempt to write a readonly database", RegexOptions.IgnoreCase)]
    private static partial Regex SqliteShut();

    // A path as a variable's whole value, or the file of a SQLite connection string or URL.
    [GeneratedRegex("""^(?:.*?(?<sqlite>\b(?:Data ?Source|Filename)\s*=\s*|\bfile:(?://)?|\bsqlite3?:(?:///)?))?(?<path>/[^/;?"'\s][^;?"'\s]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex DataPath();

    [GeneratedRegex(@"\.(db|db3|sqlite|sqlite3)$", RegexOptions.IgnoreCase)]
    private static partial Regex DatabaseFile();

    // A variable that says where the app's files go: UPLOADS_DIR, Files__Folder, STORAGE_PATH; not BASE_PATH.
    [GeneratedRegex("(data|storage|uploads?|files?|media|db|database|sqlite|backups?|attachments?|e?mails?|documents?|images?)[_.-]*(dir|directory|path|folder|folder_?path|root|location)$", RegexOptions.IgnoreCase)]
    private static partial Regex KeepsFiles();

    // A file's name in a value, with the ./ before it: Data Source=app.db, file:./dev.db, app.db.
    [GeneratedRegex("""(?:^|[=:])(?<whole>(?:\./)?(?<file>[^/\\=:;?"'\s]+\.[A-Za-z][A-Za-z0-9]*))(?=$|[;?])""")]
    private static partial Regex FileInValue();
}
