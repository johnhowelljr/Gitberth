using System.Text.RegularExpressions;

namespace Gitberth.Diagnosis;

// Building: the code and images that couldn't be fetched, the services a build can't reach, and the code that doesn't compile.
// What stops the install of its packages is in DiagnosisRules.Install.cs.
public static partial class DiagnosisRules
{
    // What stopped the build: the first of these it is, as the later ones may only follow from it.
    private static IEnumerable<Finding> OfBuild(DiagnosisFacts f)
    {
        // Whatever was being done, it stops at the first two.
        var found = NoRoom(f) ?? NoMorePulls(f) ?? (f.Log.Started ? null
            : NoCode(f) ?? NoBaseImage(f) ?? OfInstall(f) ?? OutOfReach(f) ?? NoDownload(f) ?? NotFound(f) ?? NoBuildScript(f)
                ?? Linted(f) ?? NotCompiled(f) ?? NoTool(f) ?? BadLine(f) ?? NotCopied(f));
        return found is null ? [] : [found];
    }

    private static Finding? NoRoom(DiagnosisFacts f) => First(Ends(f), DiskFull()) is not { } full ? null
        : new Finding("disk", FindingLevel.Problem, "The server's disk is full",
            "There was no room left to write to, so the build or the new container stopped.",
            "Free some space on the Settings page (Disk): old images and the build cache are the most of it. Then deploy it again.")
        {
            Line = LogText.Quote(full.Line, full.Match), Link = new("Disk", "settings#disk"),
        };

    private static Finding? NoMorePulls(DiagnosisFacts f) => First(Ends(f), PullLimit()) is not { } limit ? null
        : new Finding("pull-limit", FindingLevel.Problem, "Docker Hub's limit on downloads is reached",
            "Docker Hub lets a server download only so many images in a few hours, and this one used them up.",
            "Sign in to Docker Hub on the Settings page (Registries): a free account has a higher limit. Or wait a few hours and deploy it again.")
        {
            Line = LogText.Quote(limit.Line, limit.Match), Link = new("Registries", "settings#registries"), Fix = f.Deploys ? Again(f) : null,
        };

    // git's and the hosts' refusals are Gitberth's own words already: they say what to do.
    private static Finding? NoCode(DiagnosisFacts f)
    {
        if (f.Error is not { } error || NoAccess().Match(error) is not { Success: true } refused) return null;
        var branch = refused.Groups["branch"].Success;
        var (label, page) = branch ? ("Source", f.Page("settings#sec-source"))
            : error.Contains("GitLab", StringComparison.Ordinal) ? ("GitLab", "settings#gitlab")
            : error.Contains("Git hosts", StringComparison.Ordinal) ? ("Git hosts", "settings#git-hosts") : ("GitHub", "settings#github");
        return new Finding(branch ? "branch" : "repo-access", FindingLevel.Problem, branch ? "Its branch is gone" : "Gitberth can't get the code",
            error, branch ? "Pick a branch the repo has (Settings › Source), and deploy it again." : $"Put that right on the Settings page ({label}), and deploy it again.")
        {
            Link = new(label, page), Fix = Again(f),
        };
    }

    // The image it's built on: its registry doesn't have it, doesn't give it out, or isn't there at all. Any other trouble with
    // it passes by itself.
    private static Finding? NoBaseImage(DiagnosisFacts f)
    {
        const string Asking = "load metadata for ";
        var named = First(f.Log.Build, NoImage());
        var image = named is { } n ? Of(n.Match, "image")
            : f.Log.FailedStep is { } step && step.StartsWith(Asking, StringComparison.Ordinal) ? HubPrefix().Replace(step[Asking.Length..], "") : null;
        if (image is null) return null;
        if (First(f.Log.Build, Withheld()) is { } refused)
            return new Finding("base-image", FindingLevel.Problem, $"Its registry doesn't give out {image}",
                "The image it's built on is private, or it isn't there: a registry says the same for both to someone who isn't signed in.",
                "Check the image's name and tag in the Dockerfile's FROM line. For a private image, sign in to its registry on the Settings page (Registries).")
            {
                Line = LogText.Quote(refused.Line, refused.Match), Link = new("Registries", "settings#registries"),
            };
        if (First(f.Log.Build, NoHost()) is { } nobody)
            return new Finding("base-image", FindingLevel.Problem, $"It can't find {Of(nobody.Match, "host")}",
                $"The image it's built on is {image}, and no server answers by that registry's name.",
                "Correct the registry's address in the Dockerfile's FROM line. If it's right, check the server's connection and DNS, and deploy it again.")
            {
                Line = LogText.Quote(nobody.Line, nobody.Match), Fix = Again(f),
            };
        if (named is not { } gone || !gone.Line.EndsWith(": not found", StringComparison.Ordinal)) return null;
        return new Finding("base-image", FindingLevel.Problem, $"There's no image {image}",
            f.OwnDockerfile ? "The Dockerfile starts from an image its registry doesn't have by that name and tag." : "It's built on that image for the version the project asks for, and there's no such version.",
            f.OwnDockerfile ? "Correct the image's name and tag in the Dockerfile's FROM line, and push."
                : "Correct the version the project asks for (for Node.js, in .nvmrc, package.json's engines or Settings › Build and start), and deploy it again.")
        {
            Line = LogText.Quote(gone.Line, gone.Match), Link = BuildLink(f),
        };
    }

    // The build asks what only the running app can reach: its database, another container.
    private static Finding? OutOfReach(DiagnosisFacts f)
    {
        var lines = f.Log.Build.Where(l => !l.StartsWith("npm ", StringComparison.Ordinal)).ToList();
        var refused = First(lines, Refused());
        var nobody = refused is null ? First(lines, NoHost()) : null;
        if ((refused ?? nobody) is not { } said) return null;
        var host = Of(said.Match, "host");
        var named = host.Length > 0 ? f.Env.FirstOrDefault(e => HostIn(e.Value, host)) : null;
        // A name with a dot that none of its settings has is the internet's: a download.
        if (nobody is not null && host.Contains('.') && named is null) return null;
        var database = refused is not null || said.Line.Contains("database", StringComparison.OrdinalIgnoreCase) || f.Databases.Any(d => d.Variable == named?.Key)
            || named is not null && (DatabaseOf(named.Key) ?? KindOfUrl(named.Value)) is not null;
        var migrates = First(f.Log.FailedStep is { } step ? f.Log.Build.Prepend(step) : f.Log.Build, Migrates());
        return new Finding(database ? "build-database" : "build-host", FindingLevel.Problem, database ? "Its build can't reach its database" : $"Its build can't reach {host}",
            $"A build runs apart from the server's containers, so {(database ? "it can't reach a database there" : "nothing answers it by that name")}. Only the running app can{(database ? "" : " reach it")}.",
            migrates is { } m ? $"Take {m.Match.Value} out of the build, and make it the app's release command (Settings › Release command): that runs where the database is, before each new version takes over."
                : "Have it asked for while the app runs, not while it's built. In Next.js, that's export const dynamic = \"force-dynamic\" in the page's file. What has to be done once for each version goes in the release command (Settings › Release command).")
        {
            Line = LogText.Quote(said.Line, said.Match), Link = ReleaseLink(f),
        };
    }

    // A download that broke off says nothing about the app; a registry nobody has heard of does.
    private static Finding? NoDownload(DiagnosisFacts f)
    {
        if (First(f.Log.Build, NoRegistry()) is { } none)
            return new Finding("download", FindingLevel.Problem, $"It can't find {Of(none.Match, "host")}",
                $"The build downloads from {Of(none.Match, "host")}, and no server answers by that name.",
                "Check the registry's address in the repo's .npmrc and its lock file. If it's right, check the server's connection and DNS, and deploy it again.") { Line = LogText.Quote(none.Line, none.Match), Fix = Again(f) };
        return First(f.Log.Build, BrokeOff()) is not { } off ? null
            : new Finding("download", FindingLevel.Problem, "A download broke off",
                "The build couldn't fetch something from the internet. That usually passes by itself.", "Deploy it again. If it keeps failing, check the server's connection and DNS.")
            {
                Line = LogText.Quote(off.Line, off.Match), Fix = Again(f),
            };
    }

    // ---- The code itself: only its author can put it right, and the line says where ----

    private const string PushIt = "Gitberth deploys the new commit by itself.";

    private static Finding? NotFound(DiagnosisFacts f)
    {
        if (First(f.Log.Build, NotThere()) is not { } missing) return null;
        var name = Of(missing.Match, "name");
        var line = LogText.Quote(missing.Line, missing.Match);
        if (missing.Match.Groups["go"].Success)
            return new Finding("import", FindingLevel.Problem, $"go.mod doesn't have {name}",
                "The code uses that module, and go.mod doesn't name it.", $"Run go get {name} on your computer, commit go.mod and go.sum, and push.") { Line = line };
        if (name.StartsWith('/'))
            return new Finding("import", FindingLevel.Problem, $"The build can't find {name}",
                "It runs that file, and it isn't there: the repo doesn't have it, or an earlier step didn't make it.", "Check that the file is committed, and that the build's command has its name right.")
            {
                Line = line, Link = BuildLink(f),
            };
        var own = name.StartsWith('.') || name.StartsWith("@/", StringComparison.Ordinal) || name.StartsWith("~/", StringComparison.Ordinal);
        return new Finding("import", FindingLevel.Problem, $"The build can't find {name}",
            own ? "The code imports a file that isn't in the repo by that name. On Linux, Button and button are two different names."
                : "The code uses a package that isn't in its package.json.",
            own ? "Check that the file is committed, and that its name has the same capital letters in the import. Then push."
                : $"Add {name} to package.json (npm install {name}), commit it with the lock file, and push.") { Line = line };
    }

    private static Finding? NoBuildScript(DiagnosisFacts f)
    {
        if (First(f.Log.Build, NoScript()) is not { } none) return null;
        var name = Of(none.Match, "name");
        return new Finding("no-script", FindingLevel.Problem, $"Its package.json has no {name} script",
            $"The build runs the {name} script, and package.json doesn't have one.",
            $"Add a {name} script to package.json, or {(f.OwnDockerfile ? "take it out of the Dockerfile" : "set the build command (Settings › Build and start)")}.")
        {
            Line = LogText.Quote(none.Line, none.Match), Link = BuildLink(f),
        };
    }

    // Code that would run, and that its own rules for how it's written don't let through.
    private static Finding? Linted(DiagnosisFacts f)
    {
        // Create React App takes every warning for a mistake where CI is set.
        if (f.Log.Build.FirstOrDefault(l => l.StartsWith("Treating warnings as errors because process.env.CI", StringComparison.Ordinal)) is { } strict)
            return new Finding("lint", FindingLevel.Problem, "Its warnings stop the build",
                "CI is set to true for the build, and Create React App then takes every warning for a mistake.",
                "Correct what the log warns about, or set CI to false on the Environment tab, with Pass to the build on.")
            {
                Line = LogText.Quote(strict), Link = new("Environment", f.Page("environment")),
                Fix = f.OwnDockerfile ? null : new($"Gitberth sets CI to false for the build, {ThenDeploys(f)}.", [new FixStep.Variable("CI", "false", BuildTime: true)]),
            };
        if (!f.Log.Build.Any(l => l.Contains("Need to disable some ESLint rules?", StringComparison.Ordinal)) || First(f.Log.Build, LintError()) is not { } mistake) return null;
        var file = f.Log.Build.TakeWhile(l => l != mistake.Line).LastOrDefault(l => l.StartsWith("./", StringComparison.Ordinal));
        return new Finding("lint", FindingLevel.Problem, "ESLint stops its build",
            $"The project's ESLint rules don't allow what's in {file ?? "its code"}, and Next.js doesn't build code they don't allow.",
            $"Correct it and push: {PushIt} Or have Next.js build without them: eslint: {{ ignoreDuringBuilds: true }} in next.config.") { Line = LogText.Quote(file is null ? mistake.Line : $"{file}:{mistake.Line}") };
    }

    private static Finding? NotCompiled(DiagnosisFacts f)
    {
        if (First(f.Log.Build, DoesNotCompile()) is not { } broken) return null;
        // A line that says no more than "Failed to compile." or where it is has the reason in the ones after it.
        var rest = f.Log.Build.SkipWhile(l => l != broken.Line).Skip(1).ToList();
        var bare = broken.Line.Length - broken.Match.Length <= 1;
        var why = bare ? Reason(rest.Where(l => !BuildKitEnd().IsMatch(l))) ?? broken.Line : broken.Line;
        // Where it is stands in that line, or in one next to it: "--> src/main.rs:1:26", "./app/page.jsx".
        var file = Of(broken.Match, "file") is { Length: > 0 } at ? at : (bare ? rest.TakeWhile(l => l != why).Append(why) : rest.Take(3))
            .Select(l => Of(DoesNotCompile().Match(l), "file") is { Length: > 0 } there ? there : Of(Where().Match(l), "file")).FirstOrDefault(n => n.Length > 0) ?? "";
        return new Finding("compile", FindingLevel.Problem, "The code doesn't compile",
            file.Length > 0 ? $"The compiler stopped at {file}." : "The compiler found a mistake in the code.", $"Correct it and push: {PushIt}") { Line = LogText.Quote(why) };
    }

    // ---- The Dockerfile's own lines ----

    // A program or a script the build runs, that isn't there or can't run.
    private static Finding? NoTool(DiagnosisFacts f)
    {
        if (First(f.Log.Build, NotExecutable()) is { } locked)
        {
            var script = Of(locked.Match, "file");
            return new Finding("not-executable", FindingLevel.Problem, $"The build isn't allowed to run {script}",
                "The file is there, and it isn't marked as a program.",
                f.Uploaded ? f.OwnDockerfile ? $"Put RUN chmod +x {script} before that line of the Dockerfile, and push." : $"Have the build run it with sh: sh {script}."
                    : $"Mark it in the repo and push: git update-index --chmod=+x {Folders.Name(script)}." + (f.OwnDockerfile ? $" Or put RUN chmod +x {script} before that line of the Dockerfile." : ""))
            {
                Line = LogText.Quote(locked.Line, locked.Match),
            };
        }
        if (First(f.Log.Build, NoCommand()) is not { } none) return null;
        var tool = Of(none.Match, "file");
        var line = LogText.Quote(none.Line, none.Match);
        if (tool.Contains('/') || tool.EndsWith(".sh", StringComparison.Ordinal))
            return new Finding("no-command", FindingLevel.Problem, $"The build can't run {tool}",
                "The file isn't there, or its first line names a shell this image doesn't have. A script saved with Windows line endings does, and so does one for bash on Alpine.",
                "Save it with Linux line endings (LF; a .gitattributes with *.sh text eol=lf keeps them), start it with #!/bin/sh, and check that the Dockerfile copies it.") { Line = line };
        // A package's own command, which package.json's script names: tsc, vite, next.
        var manager = tool is "pnpm" or "yarn" or "bun" or "npm" or "node";
        if (!manager && f.Log.FailedStep is { } step && RunsScript().IsMatch(step))
        {
            var production = f.Env.Any(e => e is { Key: "NODE_ENV", BuildTime: true, Value: "production" });
            return new Finding("no-command", FindingLevel.Problem, $"The build can't find {tool}",
                production ? $"package.json's script runs {tool}. NODE_ENV=production is passed to the build, so the install leaves out devDependencies, where {tool}'s package usually is."
                    : $"package.json's script runs {tool}, and the package it comes with isn't installed.",
                production ? "Turn off Pass to the build for NODE_ENV on the Environment tab: the running app still gets it."
                    : $"Add the package {tool} comes with to package.json, commit it with the lock file, and push. If it's there already, in devDependencies, the install left those out: that's what NODE_ENV=production and --omit=dev do.")
            {
                Line = line, Link = production ? new("Environment", f.Page("environment")) : null,
                Fix = !production ? null : new($"Gitberth keeps NODE_ENV for the running app only, {ThenDeploys(f)}.", [new FixStep.ToBuild("NODE_ENV", On: false)]),
            };
        }
        return new Finding("no-command", FindingLevel.Problem, $"There's no {tool} where it's built",
            $"The build runs {tool}, and its image doesn't have it.",
            !f.OwnDockerfile ? $"Have the build install {tool} first, or correct the command (Settings › Build and start)."
                : tool is "pnpm" or "yarn" or "bun" ? $"Put RUN npm install -g {tool} before that line of the Dockerfile." : $"Install {tool} before that line of the Dockerfile, or start from an image that has it.")
        {
            Line = line, Link = BuildLink(f),
        };
    }

    private static Finding? BadLine(DiagnosisFacts f) => First(f.Log.Build, BadDockerfile()) is not { } unread ? null
        : new Finding("dockerfile", FindingLevel.Problem, $"The Dockerfile has a mistake on line {Of(unread.Match, "line")}",
            $"Docker can't read it there: {Of(unread.Match, "why")}.", $"Correct that line and push: {PushIt}") { Line = LogText.Quote(unread.Line, unread.Match) };

    private static Finding? NotCopied(DiagnosisFacts f)
    {
        if (First(f.Log.Build, NothingToCopy()) is not { } copy) return null;
        var path = Of(copy.Match, "path");
        var line = LogText.Quote(copy.Line, copy.Match);
        // From an earlier stage: the build wrote it somewhere else.
        if (f.Log.FailedStep is { } step && CopiesFrom().Match(step) is { Success: true } from)
            return new Finding("copy", FindingLevel.Problem, $"The build didn't make {path}",
                f.OwnDockerfile ? $"The Dockerfile takes it from its {Of(from, "stage")} stage, and nothing there wrote it." : "That's where Gitberth looks for what the build made, and the build wrote it somewhere else.",
                f.OwnDockerfile ? "See where the build writes its files (often dist, build or out), and correct the path in that COPY line."
                    : "Set the output folder to the one the build writes to (Settings › Build and start).")
            {
                Line = line, Link = BuildLink(f),
            };
        return new Finding("copy", FindingLevel.Problem, $"The Dockerfile copies {path}, which isn't there",
            "A COPY line of the Dockerfile names something the repo doesn't have, or that .dockerignore leaves out.",
            "Correct the path in the Dockerfile, or take it out of .dockerignore. If the app is in a subfolder of the repo, set it (Settings › Source).")
        {
            Line = line, Link = new("Source", f.Page("settings#sec-source")),
        };
    }

    // Not a full disk: ENOSPC: System limit for number of file watchers reached.
    [GeneratedRegex("no space left on device|ENOSPC: (?!System limit)|Docker's disk is full", RegexOptions.IgnoreCase)]
    private static partial Regex DiskFull();

    [GeneratedRegex("toomanyrequests|You have reached your (?:unauthenticated )?pull rate limit|limit on pulls is reached", RegexOptions.IgnoreCase)]
    private static partial Regex PullLimit();

    // Gitberth's own words for git's refusals (GitClient.Explain).
    [GeneratedRegex("(?<branch>^Branch '.+' doesn't exist in )|rejected the token|needs an? (?:GitHub token|GitLab token|SSH key|sign-in)|refused (?:the token|the credentials|Gitberth's SSH key)|can't find [^,]+(?:, or (?:your token|the credentials) can't see it|\\. If it's private)")]
    private static partial Regex NoAccess();

    // BuildKit's: node:99-alpine: failed to resolve source metadata for docker.io/library/node:99-alpine: … not found.
    [GeneratedRegex("failed to resolve source metadata for (?:docker\\.io/(?:library/)?)?(?<image>\\S+?): ")]
    private static partial Regex NoImage();

    // Where Docker Hub's images are, which their names leave out.
    [GeneratedRegex("^docker\\.io/(?:library/)?")]
    private static partial Regex HubPrefix();

    // How registries say no: 401 and 403, and Docker Hub's "pull access denied".
    [GeneratedRegex(@"\b(?:pull access denied|401 Unauthorized|403 Forbidden|insufficient_scope|authorization failed|unauthorized: )", RegexOptions.IgnoreCase)]
    private static partial Regex Withheld();

    // The commands that change a database's tables.
    [GeneratedRegex(@"\b(?:prisma (?:migrate (?:deploy|dev|reset)|db (?:push|seed))|drizzle-kit (?:migrate|push)|knex migrate:latest|sequelize db:migrate|typeorm migration:run|(?:rails|rake) db:(?:migrate|prepare)|manage\.py migrate|alembic upgrade head|artisan migrate)\b")]
    private static partial Regex Migrates();

    // npm's, pnpm's and yarn's: request to http://npm.example/x failed, reason: getaddrinfo ENOTFOUND npm.example.
    [GeneratedRegex(@"(?:failed, reason|https?://\S+?): getaddrinfo ENOTFOUND (?<host>\w[\w.-]*)")]
    private static partial Regex NoRegistry();

    // Not a mistake in the code, though it reads like one: next/font fetches its fonts from Google. "unexpected EOF while …"
    // is one, Python's or a shell's.
    [GeneratedRegex(@"\b(?:ETIMEDOUT|ECONNRESET|EAI_AGAIN|ERR_SOCKET_TIMEOUT)\b|TLS handshake timeout|i/o timeout|Temporary failure (?:in name resolution|resolving)|Connection reset by peer|unexpected EOF(?! while)|502 Bad Gateway|503 Service Unavailable|Failed to fetch .{1,60} from Google Fonts|An error occurred in `next/font`", RegexOptions.IgnoreCase)]
    private static partial Regex BrokeOff();

    [GeneratedRegex("""
        (?:Can't\ resolve|Could\ not\ resolve|Cannot\ find\ module|Rollup\ failed\ to\ resolve\ import|Failed\ to\ resolve\ import)\ ['"](?<name>[^'"]+)['"]
        | (?<go>no\ required\ module\ provides\ package)\ (?<name>[^\s;]+)
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NotThere();

    // Next.js's, under the file's name: 1:44  Error: `'` can be escaped with …  react/no-unescaped-entities.
    [GeneratedRegex(@"^\d+:\d+\s+Error: ")]
    private static partial Regex LintError();

    // A compiler's own form, with the file and the line: C#, TypeScript, Go, Java, esbuild and Vite; and frameworks' words for it.
    [GeneratedRegex("""
        (?<!\S)(?:(?<file>[^\s(:]+\(\d+,\d+\)):|(?<file>[^\s(:]+:\d+:\d+)\ -)\ error\ (?:CS|TS|FS|NETSDK|MSB|RZ)\d+
        | ^(?<file>[^\s:]+\.(?:go|rs|java|kt|swift):\d+(?::\d+)?):\ (?!warning)
        | ^(?<file>[^\s:]+\.(?:[mc]?[jt]sx?|vue|svelte|s?css):\d+:\d+):\ ERROR:
        | ^(?<file>\./\S+\.(?:tsx?|jsx?|mjs|vue|svelte):\d+:\d+)
        | ^\[vite:[\w:-]+\]\ (?<file>[^\s()]+\.\w+\ \(\d+:\d+\)):[ ]
        | ^\[ERROR\]\ (?<file>[^\s:]+\.(?:java|kt|scala):\[\d+,\d+\])[ ]
        | ^error\[E\d+\]:
        | ^Type\ error:\s
        | ^SyntaxError:\s
        | ^Failed\ to\ compile\b
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex DoesNotCompile();

    // A file on a line of its own beside a compiler's words: Rust's "--> src/main.rs:1:26", Next.js's "./app/page.jsx".
    [GeneratedRegex(@"^(?:--> (?<file>[^\s:]+:\d+:\d+)|(?<file>\./[^\s:]+\.\w+))$")]
    private static partial Regex Where();

    // A step that runs one of package.json's scripts: RUN npm run build, RUN --mount=… pnpm build.
    [GeneratedRegex(@"\b(?:npm (?:run|run-script|exec)|pnpm|yarn|bun run|npx|bunx) (?!install\b|add\b|ci\b)[\w:.-]+")]
    private static partial Regex RunsScript();

    // BuildKit's: dockerfile parse error on line 5: unknown instruction: RUNN (did you mean RUN?)
    [GeneratedRegex(@"dockerfile parse error on line (?<line>\d+): (?<why>.+?)\.?$")]
    private static partial Regex BadDockerfile();

    // BuildKit's: "/dist": not found.
    [GeneratedRegex("failed to (?:calculate checksum|compute cache key).*\"(?<path>/[^\"]*)\": not found")]
    private static partial Regex NothingToCopy();

    [GeneratedRegex(@"^(?:COPY|ADD) .*?--from=(?<stage>\S+)")]
    private static partial Regex CopiesFrom();
}
