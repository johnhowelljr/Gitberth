using System.Globalization;
using System.Text.RegularExpressions;
using Gitberth.Disk;

namespace Gitberth.Diagnosis;

// Starting: memory, a command that isn't there, a script that can't run, a program that ends by itself.
public static partial class DiagnosisRules
{
    private const long MiB = 1024 * 1024;

    // Twice what it has, and never less than this: most frameworks start in it.
    private const long LeastMemory = 512 * MiB;

    private static IEnumerable<Finding> OfMemory(DiagnosisFacts f)
    {
        var heap = First(f.Log.Said, HeapFull());
        // The kernel stops what takes the last of the memory: 137 is what's left of it, for a step of the build too.
        var step = f.Log.Started ? null : f.Log.Build.FirstOrDefault(l => l.EndsWith("did not complete successfully: exit code: 137", StringComparison.Ordinal));
        var killed = step is not null || f.Error is { } e && (e.Contains("ran out of memory", StringComparison.Ordinal) || ExitCode(e) == 137);
        if (heap is null && !killed) yield break;
        var line = heap is { } h ? LogText.Quote(h.Line, h.Match) : step is not null ? LogText.Quote(step) : f.Error;

        // A build has the whole server's memory: it's Node's own limit it ran into.
        if (!f.Log.Started)
        {
            var node = heap?.Match.Groups["node"].Success == true;
            yield return new Finding("memory", FindingLevel.Problem, "Its build ran out of memory",
                node ? "Node.js stops at a limit of its own, and this build needs more than that." : "The build needed more memory than the server had free.",
                node ? "Set NODE_OPTIONS to --max-old-space-size=4096 on the Environment tab, and turn on Pass to the build for it (the wrench in its row)." : "Give the server more memory, or stop something else on it while this builds.")
            {
                Line = line, Link = new("Environment", f.Page("environment")),
                Fix = node && !f.Has("NODE_OPTIONS") ? new($"Gitberth lets the build use up to 4 GB (NODE_OPTIONS), {ThenDeploys(f)}.", [new FixStep.Variable("NODE_OPTIONS", "--max-old-space-size=4096", BuildTime: true)]) : null,
            };
            yield break;
        }

        var link = new FindingLink("Resources", f.Page("settings#sec-resources"));
        if (f.Settings.Resources.MemoryBytes is not ({ } limit and > 0))
        {
            yield return new Finding("memory", FindingLevel.Problem, "It ran out of memory",
                killed ? "The server had no memory left to give it: it has no limit of its own." : "The program stopped at the limit it sets itself.",
                killed ? "Stop something else on the server, give the server more memory, or have the app use less." : "Raise the program's own limit (for Node.js, NODE_OPTIONS=--max-old-space-size=2048), or have it use less.")
            {
                Line = line, Link = link,
            };
            yield break;
        }
        var more = Math.Max(LeastMemory, limit * 2);
        yield return new Finding("memory", FindingLevel.Problem, "It ran out of memory",
            $"It may use {DiskText.Size(limit)}, and it needed more than that.", "Raise its memory limit (Settings › Resources).")
        {
            Line = line, Link = link,
            Fix = new($"Gitberth raises its memory limit to {DiskText.Size(more)}, {ThenDeploys(f)}.", [new FixStep.Memory(more)]),
        };
    }

    // What kept the program from starting, or stopped it as it did: the first of these it is.
    private static IEnumerable<Finding> OfStart(DiagnosisFacts f)
    {
        if (!f.Log.Started) return [];
        var found = WrongProcessor(f) ?? NotAProgram(f) ?? NoProgram(f) ?? NothingBuilt(f) ?? OtherPlatform(f) ?? NoOwnFile(f) ?? NotInstalled(f)
            ?? NoStartScript(f) ?? WrongModules(f) ?? CodeMistake(f) ?? NoFile(f) ?? NginxMistake(f) ?? Ended(f);
        return found is null ? [] : [found];
    }

    // The command that didn't run, and where it's set: the release command's, the app's own, or the image's.
    private static (string Name, string Where, FindingLink Link) CommandOf(DiagnosisFacts f) =>
        f.Releasing ? ("release command", "Settings › Release command", ReleaseLink(f))
        : f.Builds ? ("start command", "Settings › Build and start", new("Build and start", f.Page("settings#sec-build")))
        : ("command", "Settings › Command", new("Command", f.Page("settings#sec-command")));

    private static Finding? WrongProcessor(DiagnosisFacts f) => First(Ends(f), OtherProcessor()) is not { } format ? null
        : new Finding("processor", FindingLevel.Problem, "It's made for another kind of processor",
            "The program in the image is for another processor than this server's (ARM and Intel/AMD can't run each other's), or its script doesn't start with #!/bin/sh.",
            "Use an image made for this server's processor, or take --platform out of the Dockerfile. For a script, make #!/bin/sh its first line.") { Line = LogText.Quote(format.Line, format.Match) };

    private static Finding? NotAProgram(DiagnosisFacts f)
    {
        if (First(Ends(f), NotExecutable()) is not { } locked || ShellWrote(f, locked.Match) is not null) return null;
        var file = Of(locked.Match, "file");
        return new Finding("not-executable", FindingLevel.Problem, $"It isn't allowed to run {file}",
            "The file is there, and it isn't marked as a program.",
            f.Uploaded ? $"Put RUN chmod +x {file} in the Dockerfile, or start it with sh: sh {file}."
                : f.Builds ? $"Mark it in the repo and push: git update-index --chmod=+x {Folders.Name(file)}. Or add RUN chmod +x {file} to the Dockerfile." : $"Correct its command (Settings › Command): that file isn't a program the image can run.")
        {
            Line = LogText.Quote(locked.Line, locked.Match),
        };
    }

    // The file a shell says it may not open: only a program it couldn't run ends it with 126, anything else it tried to write.
    private static string? ShellWrote(DiagnosisFacts f, Match locked) =>
        Of(locked, "file") is ['/', ..] file && f.Error is { } error && ExitCode(error) is { } code and not 126 && code != 255 ? file : null;

    private static Finding? NoProgram(DiagnosisFacts f)
    {
        if (First(Ends(f), NoCommand()) is not { } none) return null;
        var file = Of(none.Match, "file");
        var (command, where, link) = CommandOf(f);
        // A script that is there and "isn't": its first line ends in a Windows line ending, so /bin/sh\r is what's missing.
        var script = file.EndsWith(".sh", StringComparison.Ordinal);
        return new Finding("no-command", FindingLevel.Problem, $"There's no {file} in its image",
            script ? $"Its {command} runs {file}. Either the file isn't in the image, or its first line names a shell the image doesn't have. One saved with Windows line endings does, and so does one for bash on Alpine."
                : $"Its {command} runs {file}, and the image doesn't have it.",
            script ? "Save the script with Linux line endings (LF; a .gitattributes with *.sh text eol=lf keeps them), start it with #!/bin/sh, and check that the Dockerfile copies it."
                : f.Builds && file.Contains('/') ? $"Correct the {command} ({where}), or have the build put the file there.{(f.OwnDockerfile ? " Check that the Dockerfile's last stage copies it." : "")}"
                : f.Builds ? $"Have the build install {file}, or correct the {command} ({where})." : $"Correct its command ({where}), or leave it empty to use the image's own.")
        {
            Line = LogText.Quote(none.Line, none.Match), Link = link,
        };
    }

    // next start serves what next build made.
    private static Finding? NothingBuilt(DiagnosisFacts f)
    {
        if (f.Log.App.FirstOrDefault(l => l.Contains("Could not find a production build in the ", StringComparison.Ordinal)) is not { } line) return null;
        return new Finding("next-build", FindingLevel.Problem, "Its image has no build of the site",
            "next start serves what next build made, and the image doesn't have that.",
            f.OwnDockerfile ? "Add RUN npm run build to the Dockerfile after the line that copies the code. With more than one stage, copy .next into the last one too."
                : "Add a build script to package.json (\"build\": \"next build\"), or set the build command to npx next build (Settings › Build and start).")
        {
            Line = LogText.Quote(line), Link = BuildLink(f),
        };
    }

    // The program's own file: the command names what the build didn't make, or what the image doesn't have.
    private static Finding? NoOwnFile(DiagnosisFacts f)
    {
        var none = First(Ends(f), NoProgramFile());
        // A module by its path is the program's own file; a Python one that gunicorn was told to load is too.
        if (none is null && First(f.Log.App, NoModule()) is { } module
            && (Of(module.Match, "name")[0] is '/' or '.' || module.Match.Groups["python"].Success && f.Log.App.Any(l => l.EndsWith(", in import_app", StringComparison.Ordinal)))) none = module;
        if (none is not { } said) return null;
        var name = Of(said.Match, "name");
        var (command, where, link) = CommandOf(f);
        return new Finding("no-module", FindingLevel.Problem, $"It can't find its file {name}",
            $"Its {command} names a file that isn't in the image: {(f.Builds ? "the build puts it somewhere else, or didn't make it" : "it's somewhere else in it, or has another name")}.",
            f.Builds ? $"Correct the {command}, or the build command that makes the file ({where}). With a Dockerfile of your own, check that its last stage copies the file." : $"Correct its command ({where}), or leave it empty to use the image's own.")
        {
            Line = LogText.Quote(said.Line, said.Match), Link = link,
        };
    }

    private static Finding? NotInstalled(DiagnosisFacts f)
    {
        if (First(f.Log.App, NoModule()) is not { } module) return null;
        var name = Of(module.Match, "name");
        return new Finding("no-module", FindingLevel.Problem, $"It can't find the package {name}",
            $"The code uses {name}, and it isn't installed in the image.",
            module.Match.Groups["python"].Success ? $"Add the package that has {name} to the project's dependencies (requirements.txt or pyproject.toml), and push."
                : module.Match.Groups["ruby"].Success ? $"Add {name} to the Gemfile (bundle add {name}), commit it with Gemfile.lock, and push."
                : $"Add {name} to dependencies in package.json, not devDependencies, commit it with the lock file, and push.") { Line = LogText.Quote(module.Line, module.Match) };
    }

    private static Finding? NoStartScript(DiagnosisFacts f)
    {
        var (command, where, link) = CommandOf(f);
        if (First(f.Log.App, NoManifest()) is { } nothing)
            return new Finding("no-project-file", FindingLevel.Problem, $"There's no {ManifestOf(nothing.Match)} in its image",
                $"Its {command} reads {ManifestOf(nothing.Match)} in the folder it starts in, and it isn't there.",
                f.OwnDockerfile ? $"Have the Dockerfile's last stage copy it, and check its WORKDIR." : $"Correct the {command} ({where}).") { Line = LogText.Quote(nothing.Line, nothing.Match), Link = link };
        if (First(f.Log.App, NoScript()) is not { } none) return null;
        var name = Of(none.Match, "name");
        return new Finding("no-script", FindingLevel.Problem, $"Its package.json has no {name} script",
            $"Its {command} runs the {name} script, and package.json doesn't have one.",
            $"Add a {name} script to package.json, or set its {command} ({where}).")
        {
            Line = LogText.Quote(none.Line, none.Match), Link = link,
        };
    }

    // ---- The code itself, as it's read ----

    // Node.js has two kinds of modules, and package.json says which one a .js file is.
    private static Finding? WrongModules(DiagnosisFacts f)
    {
        if (First(f.Log.App, ModuleKind()) is not { } mixed) return null;
        var line = LogText.Quote(mixed.Line, mixed.Match);
        return mixed.Match.Groups["import"].Success
            ? new Finding("modules", FindingLevel.Problem, "Its code uses import where Node.js doesn't expect it",
                "Without \"type\": \"module\" in package.json, Node.js reads a .js file as CommonJS, which has require and no import.",
                $"Put \"type\": \"module\" in package.json, or name the file .mjs, and push. If it's TypeScript, have the build compile it, and start what it makes.") { Line = line }
            : mixed.Match.Groups["require"].Success
            ? new Finding("modules", FindingLevel.Problem, "Its code uses require in an ES module",
                "package.json says \"type\": \"module\", so Node.js reads its .js files as ES modules, which have import and no require.",
                "Name the file .cjs, or use import in it, and push.") { Line = line }
            : new Finding("modules", FindingLevel.Problem, "It loads a package with require that only allows import",
                "The package is an ES module, and this version of Node.js doesn't load those with require.",
                "Use import (or await import()) for it, or an older version of the package. Node.js 22 and later allow it (Settings › Build and start).") { Line = line };
    }

    // A mistake the language finds as it reads the code. What isn't JSON is what it was given, not its code.
    private static Finding? CodeMistake(DiagnosisFacts f)
    {
        if (First(f.Log.App.Where(l => !l.Contains("JSON", StringComparison.Ordinal)), Syntax()) is not { } wrong) return null;
        var file = Of(wrong.Match, "file") is { Length: > 0 } said ? $"{said}:{Of(wrong.Match, "line")}"
            : f.Log.App.TakeWhile(l => l != wrong.Line).Select(l => At().Match(l)).LastOrDefault(m => m.Success) is { } at ? $"{Of(at, "file")}:{Of(at, "line")}" : "";
        return new Finding("code", FindingLevel.Problem, "Its code has a mistake in it",
            file.Length > 0 ? $"It can't be read at {file}." : "The program can't read its own code.", $"Correct it and push: {PushIt}") { Line = LogText.Quote(wrong.Line, wrong.Match) };
    }

    // A file it opens as it starts, when that's what stops it.
    private static Finding? NoFile(DiagnosisFacts f)
    {
        if (Reason(f.Log.App) is not { } line || FileMissing().Match(line) is not { Success: true } none) return null;
        var path = Of(none, "path");
        return new Finding("no-file", FindingLevel.Problem, $"It can't find {path}",
            "It opens that file as it starts, and its container doesn't have it.",
            (f.Builds ? "If it's the repo's, check that it's committed, that .dockerignore doesn't leave it out, and that the Dockerfile copies it. " : "")
                + "If it's a file only this server should have, add it under Config files (Settings): Gitberth puts it at that path.")
        {
            Line = LogText.Quote(line, none), Link = new("Config files", f.Page("settings#sec-configs")),
        };
    }

    private static Finding? NginxMistake(DiagnosisFacts f) => First(f.Log.App, NginxRefused()) is not { } bad ? null
        : new Finding("nginx", FindingLevel.Problem, "Its nginx settings have a mistake",
            $"nginx stopped at {Of(bad.Match, "file")}: {Of(bad.Match, "why")}.", f.Builds ? $"Correct that line and push: {PushIt}" : "Correct that line of the file (Settings › Config files, or the folder it's mounted from), and start it again.") { Line = LogText.Quote(bad.Line, bad.Match) };

    // It ended by itself, with nothing wrong: nothing in it keeps running.
    private static Finding? Ended(DiagnosisFacts f)
    {
        if (f.Error is not { } error || ExitCode(error) != 0 || f.Log.App.Any(l => Error().IsMatch(l) || Loud().IsMatch(l))) return null;
        var (command, where, link) = CommandOf(f);
        return new Finding("ended", FindingLevel.Problem, "It finished and stopped",
            "It ended by itself without an error. Gitberth runs programs that stay up, like a website or a worker, and this one did its work and left.",
            $"Have it start the program that keeps running (its {command}, {where}). For work done now and then, use a scheduled job instead.")
        {
            Line = f.Log.App.LastOrDefault() is { } last ? LogText.Quote(last) : error, Link = link,
        };
    }

    /// <summary>The code in "The new container exited (code 137)."; null when it says none.</summary>
    private static int? ExitCode(string error) =>
        Code().Match(error) is { Success: true } m && int.TryParse(m.Groups["code"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ? code : null;

    [GeneratedRegex(@"(?<node>JavaScript heap out of memory)|java\.lang\.OutOfMemoryError|\bOut of memory: Killed process\b|Allowed memory size of \d+ bytes exhausted|worker exited with code: null and signal: SIGKILL")]
    private static partial Regex HeapFull();

    [GeneratedRegex(@"exited \(code (?<code>-?\d+)\)")]
    private static partial Regex Code();

    [GeneratedRegex("exec format error", RegexOptions.IgnoreCase)]
    private static partial Regex OtherProcessor();

    [GeneratedRegex("""exec:? "?(?<file>[^\s":]+)"?: permission denied|^(?:/bin/)?(?:ba)?sh: (?:\d+: |line \d+: )?(?<file>\S+): Permission denied$""", RegexOptions.IgnoreCase)]
    private static partial Regex NotExecutable();

    // A program that isn't there, as Docker, a shell and node's image say it.
    [GeneratedRegex("""
        exec:?\ "(?<file>[^"]+)":\ (?:executable\ file\ not\ found|stat\ \S+:\ no\ such\ file|no\ such\ file)
        | ^exec\ (?<file>\S+):\ no\ such\ file\ or\ directory
        | ^(?:/bin/)?(?:ba)?sh:\ (?:\d+:\ |line\ \d+:\ )?(?<file>[^\s:]+):\ (?:command\ )?not\ found
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NoCommand();

    [GeneratedRegex("""(?:Cannot find module|Cannot find package|Could not resolve) '(?<name>[^']+)'|(?<python>ModuleNotFoundError): No module named '(?<name>[^']+)'|(?<ruby>cannot load such file) -- (?<name>[^\s(]+)""")]
    private static partial Regex NoModule();

    // The file a program was told to run, as python, dotnet, java, php, ruby and uvicorn say they can't find it.
    [GeneratedRegex("""
        can't\ open\ file\ '(?<name>[^']+)':\ \[Errno\ 2\]
        | You\ intended\ to\ execute\ a\ \.NET\ program,\ but\ dotnet-(?<name>\S+)\ does\ not\ exist
        | The\ application\ to\ execute\ does\ not\ exist:\ '(?<name>[^']+)'
        | Unable\ to\ access\ jarfile\ (?<name>\S+)
        | Could\ not\ find\ or\ load\ main\ class\ (?<name>\S+)
        | Could\ not\ open\ input\ file:\ (?<name>\S+)
        | ^ruby:\ No\ such\ file\ or\ directory\ --\ (?<name>\S+)
        | Error\ loading\ ASGI\ app\.\ Could\ not\ import\ module\ "(?<name>[^"]+)"
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NoProgramFile();

    [GeneratedRegex(@"(?<import>Cannot use import statement outside a module)|(?<require>require is not defined in ES module scope)|\[ERR_REQUIRE_ESM\]")]
    private static partial Regex ModuleKind();

    // Node.js's and Python's, then PHP's, which has the place in it.
    [GeneratedRegex(@"^(?:SyntaxError|IndentationError|TabError): |\bParse error: .+ in (?<file>/\S+) on line (?<line>\d+)")]
    private static partial Regex Syntax();

    // Where it is, on a line before: Node.js's "file:///app/a.js:1" and "/app/a.js:1", Python's 'File "/app/a.py", line 1'.
    [GeneratedRegex("""^(?:(?:file://)?(?<file>/[^\s:]+):(?<line>\d+)|File "(?<file>[^"]+)", line (?<line>\d+).*)$""")]
    private static partial Regex At();

    // A file that isn't there, as each language says it: Node.js, Python, .NET, Go, PHP, nginx and redis.
    [GeneratedRegex("""
        ENOENT:\ no\ such\ file\ or\ directory,\ (?:open|stat|scandir|access)\ '(?<path>[^']+)'
        | \[Errno\ 2\]\ No\ such\ file\ or\ directory:\ '(?<path>[^']+)'
        | Could\ not\ find\ file\ '(?<path>[^']+)'
        | \bopen\ (?<path>[^\s:]+):\ no\ such\ file\ or\ directory
        | \((?<path>[^()\s]+)\):\ [Ff]ailed\ to\ open\ stream:\ No\ such\ file
        | \b(?:open|BIO_new_file)\(\)?\ ?"(?<path>[^"]+)"\)?\ failed\ \((?:2:|SSL:)
        | can't\ open\ config\ file\ '(?<path>[^']+)'
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex FileMissing();

    // nginx: [emerg] unknown directive "listn" in /etc/nginx/nginx.conf:1. A name nobody answers to isn't a mistake of the file's (NoHost).
    [GeneratedRegex(@"^nginx: \[emerg\] (?!host not found )(?<why>.+) in (?<file>\S+:\d+)$")]
    private static partial Regex NginxRefused();

    // A script package.json doesn't have, as npm, pnpm, yarn (its first version and the later ones) and bun say it.
    [GeneratedRegex("""
        [Mm]issing\ script:\ "?(?<name>[\w:.-]+)
        | ERR_PNPM_NO_SCRIPT\S*\s+Missing\ script\ (?<name>[\w:.-]+)
        | error\ Command\ "(?<name>[\w:.-]+)"\ not\ found
        | Couldn't\ find\ a\ script\ named\ "(?<name>[^"]+)"
        | Script\ not\ found\ "(?<name>[^"]+)"
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NoScript();
}
