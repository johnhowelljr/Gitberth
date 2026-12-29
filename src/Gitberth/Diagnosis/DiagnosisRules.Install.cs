using System.Text.RegularExpressions;
using Gitberth.Detection;

namespace Gitberth.Diagnosis;

// Installing what a project needs: lock files, packages that aren't there or don't fit together, another version of the
// language, and what the image lacks to install them (git, a compiler, a system package).
public static partial class DiagnosisRules
{
    private static Finding? OfInstall(DiagnosisFacts f) =>
        NoProjectFile(f) ?? BadPackageJson(f) ?? LockFile(f) ?? OtherLockFile(f) ?? NoPackage(f) ?? Clash(f) ?? OtherNode(f) ?? OldToolchain(f)
            ?? NoGit(f) ?? NoCompiler(f) ?? NoSystemPackage(f) ?? NoExtension(f) ?? OtherPlatform(f);

    // ---- What Gitberth can do about it ----

    // It installs with this command instead. Null where that would change nothing: a Dockerfile of its own says how, the
    // repo's vercel.json does, there's more than one folder to install in, or it's this command already.
    private static FindingFix? InstallWith(DiagnosisFacts f, string command, string words) =>
        f.OwnDockerfile || f.BuildSettings.InstallCommand == command || RepoInstalls(f) ? null
            : new($"Gitberth installs with {command}{words}, {ThenDeploys(f)}.", [new FixStep.Install(command)]);

    // The lines of a deploy's log that say the repo decides how it's installed (DetectionResult.RepoSays).
    private static bool RepoInstalls(DiagnosisFacts f) =>
        f.Log.Lines.Any(l => l.Text is RepoWords.VercelInstalls or RepoWords.VercelInstallsAndBuilds or RepoWords.RootInstalls || l.Text.StartsWith(RepoWords.OthersInstall, StringComparison.Ordinal));

    // The install that failed, with these Debian packages put in its image first. Null when it isn't one of Gitberth's own
    // Node.js images, which are Debian's.
    private static FindingFix? InstallAfter(DiagnosisFacts f, string packages, string words)
    {
        if (f.BuiltBy != ImageBuilder.Gitberth || f.Log.FailedStep is not { } step || InstallStep().Match(step) is not { Success: true } install) return null;
        return InstallWith(f, $"apt-get update && apt-get install -y --no-install-recommends {packages} && {Of(install, "command")}", "") is not { } fix ? null
            : fix with { Does = $"Gitberth puts {words} in the image before it installs, {ThenDeploys(f)}." };
    }

    // Railpack puts the packages this variable names in the image it builds in.
    private const string RailpackPackages = "RAILPACK_BUILD_APT_PACKAGES";

    private static FindingFix? RailpackWith(DiagnosisFacts f, string packages, string words)
    {
        if (f.BuiltBy != ImageBuilder.Railpack) return null;
        var asked = (f.ValueOf(RailpackPackages) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var more = packages.Split(' ').Except(asked, StringComparer.Ordinal).ToList();
        return more.Count == 0 ? null
            : new($"Gitberth has Railpack put {words} in the image it builds in ({RailpackPackages}), {ThenDeploys(f)}.", [new FixStep.Variable(RailpackPackages, string.Join(' ', [.. asked, .. more]), BuildTime: true)]);
    }

    // How a person puts packages of the system's in the image before the install.
    private static string AddToImage(DiagnosisFacts f, string alpine, string debian) => f.BuiltBy switch
    {
        ImageBuilder.Dockerfile => $"Put it in the image before the install: RUN apk add --no-cache {alpine} on Alpine, or RUN apt-get update && apt-get install -y {debian} on Debian and Ubuntu.",
        ImageBuilder.Railpack => $"Set {RailpackPackages} to {debian} on the Environment tab.",
        _ => $"Have the install command put it in the image first: apt-get update && apt-get install -y {debian} (Settings › Build and start).",
    };

    private static FindingLink? PackagesLink(DiagnosisFacts f) => f.BuiltBy == ImageBuilder.Railpack ? new("Environment", f.Page("environment")) : BuildLink(f);

    // ---- The project's own file ----

    private static Finding? NoProjectFile(DiagnosisFacts f)
    {
        if (First(f.Log.Build, NoManifest()) is not { } none) return null;
        // MSBuild names the project it was asked for on a line of its own: "Switch: Shop/Shop.csproj".
        const string Asked = "Switch: ";
        var file = f.Log.Build.FirstOrDefault(l => l.StartsWith(Asked, StringComparison.Ordinal)) is { } project && none.Match.Groups["dotnet"].Success ? project[Asked.Length..]
            : ManifestOf(none.Match);
        return new Finding("no-project-file", FindingLevel.Problem, $"There's no {file} where it builds",
            "The build looks for it in the folder it works in, and it isn't there.",
            "If the app is in a subfolder of the repo, set it (Settings › Source)." + (f.OwnDockerfile ? " In the Dockerfile, check that a COPY line brings the file there before this step." : ""))
        {
            Line = LogText.Quote(none.Line, none.Match), Link = new("Source", f.Page("settings#sec-source")),
        };
    }

    private static string ManifestOf(Match m) =>
        Of(m, "file") is { Length: > 0 } file ? Folders.Name(file) : m.Groups["dotnet"].Success ? "project or solution file" : m.Groups["maven"].Success ? "pom.xml" : "package.json";

    private static Finding? BadPackageJson(DiagnosisFacts f) => First(f.Log.Build, NotJson()) is not { } bad ? null
        : new Finding("package-json", FindingLevel.Problem, "Its package.json has a mistake in it",
            "It isn't valid JSON, so nothing can read what the project needs.", $"Correct it where the line says, and push: {PushIt}") { Line = LogText.Quote(bad.Line, bad.Match) };

    // ---- Lock files ----

    // The lock file is older than package.json, or not there: what a frozen install refuses, a plain one settles.
    private static Finding? LockFile(DiagnosisFacts f)
    {
        var none = First(f.Log.Build, NoLock());
        if ((none ?? First(f.Log.Build, LockBehind())) is not { } said) return null;
        var (tool, install, file) = said.Match switch
        {
            var m when m.Groups["pnpm"].Success => ("pnpm", "pnpm install --no-frozen-lockfile", "pnpm-lock.yaml"),
            var m when m.Groups["berry"].Success => ("yarn", "yarn install --no-immutable", "yarn.lock"),
            var m when m.Groups["yarn"].Success => ("yarn", "yarn install", "yarn.lock"),
            var m when m.Groups["bun"].Success => ("bun", "bun install", "bun.lock"),
            _ => ("npm", "npm install", "package-lock.json"),
        };
        return new Finding("lockfile", FindingLevel.Problem, none is null ? "Its lock file doesn't fit its package.json" : $"It has no {file}",
            none is null ? "package.json was changed without the lock file, so the exact versions to install aren't known."
                : "The build only installs the exact versions of a lock file, and the repo doesn't have one.",
            $"Run {tool} install on your computer, and commit the {file} it {(none is null ? "changes" : "makes")}. That's the lasting fix." + (f.OwnDockerfile ? $" Or have the Dockerfile install with {install}." : ""))
        {
            Line = LogText.Quote(said.Line, said.Match), Link = BuildLink(f),
            Fix = InstallWith(f, install, ", which takes the versions package.json allows"),
        };
    }

    // The same for the other languages: the lock file, what it's written from, and the command that writes it.
    private static Finding? OtherLockFile(DiagnosisFacts f)
    {
        if (First(f.Log.Build, OtherLock()) is not { } said) return null;
        var (file, project, command) = said.Match switch
        {
            var m when m.Groups["go"].Success => ("go.sum", "go.mod", "go mod tidy"),
            var m when m.Groups["cargo"].Success => ("Cargo.lock", "Cargo.toml", "cargo update --workspace"),
            var m when m.Groups["poetry"].Success => ("poetry.lock", "pyproject.toml", "poetry lock"),
            var m when m.Groups["uv"].Success => ("uv.lock", "pyproject.toml", "uv lock"),
            var m when m.Groups["composer"].Success => ("composer.lock", "composer.json", "composer update"),
            var m when m.Groups["platform"].Success => ("Gemfile.lock", "", "bundle lock --add-platform x86_64-linux"),
            var m when m.Groups["nuget"].Success => ("packages.lock.json", "its project file", "dotnet restore --force-evaluate"),
            _ => ("Gemfile.lock", "Gemfile", "bundle install"),
        };
        var none = said.Match.Groups["none"].Success;
        return new Finding("lockfile", FindingLevel.Problem,
            none ? $"It has no {file}" : project.Length == 0 ? $"Its {file} is for another kind of computer" : $"Its {file} doesn't fit {project}",
            none ? "The build only installs the exact versions of a lock file, and the repo doesn't have one."
                : project.Length == 0 ? "It was made on a Mac or on Windows, and names no versions for Linux."
                : $"It wasn't changed together with {project}, and the build only installs the versions it has.",
            $"Run {command} on your computer, commit {file}{(file == "go.sum" ? " and go.mod" : "")}, and push.") { Line = LogText.Quote(said.Line, said.Match) };
    }

    // ---- Packages ----

    // A package, or a version of one, that its registry doesn't have.
    private static Finding? NoPackage(DiagnosisFacts f)
    {
        if (First(f.Log.Build, Unpublished()) is not { } none) return null;
        var js = Of(none.Match, "js").Replace("%2f", "/", StringComparison.OrdinalIgnoreCase);
        var name = js.Length > 0 ? js : Of(none.Match, "name");
        // pip says the same of a package without that version and of one that isn't there at all, but for the versions it saw.
        var version = f.Log.Build.Any(l => l.Contains("(from versions: none)", StringComparison.Ordinal)) ? "" : Of(none.Match, "version").TrimEnd('.').TrimStart('=');
        var project = js.Length > 0 ? "package.json" : ProjectFileOf(none.Match);
        var line = LogText.Quote(none.Line, none.Match);
        if (version.Length > 0)
            return new Finding("package", FindingLevel.Problem, $"There's no {name} {version}", $"The registry has {name}, but no version like that.",
                $"Ask for a version it has in {project}, commit it with the lock file, and push.") { Line = line };
        return new Finding("package", FindingLevel.Problem, $"There's no package called {name}",
            "The registry doesn't have one by that name. It says the same about a private package to someone who isn't signed in.",
            $"Check its name in {project}." + (js.Length == 0 ? "" : " If it's private, the install needs a token its registry takes: name it in the repo's .npmrc (_authToken=${NPM_TOKEN}), and set NPM_TOKEN on the Environment tab with Pass to the build on."))
        {
            Line = line, Link = js.StartsWith('@') ? new("Environment", f.Page("environment")) : null,
        };
    }

    private static string ProjectFileOf(Match m) =>
        m.Groups["pip"].Success ? "requirements.txt or pyproject.toml" : m.Groups["composer"].Success ? "composer.json" : m.Groups["gem"].Success ? "the Gemfile"
        : m.Groups["cargo"].Success ? "Cargo.toml" : m.Groups["java"].Success ? "pom.xml or build.gradle" : "the project file";

    // Two packages that ask for different versions of the same one.
    private static Finding? Clash(DiagnosisFacts f)
    {
        if (First(f.Log.Build, PipClash()) is { } pip)
        {
            var says = f.Log.Build.SkipWhile(l => l != pip.Line).Select(l => PipWants().Match(l)).FirstOrDefault(m => m.Success);
            return new Finding("peers", FindingLevel.Problem, "Its packages don't fit together",
                $"The project asks for {Of(pip.Match, "packages")}, and there's no way to have {(Of(pip.Match, "packages").Contains(" and ", StringComparison.Ordinal) ? "both" : "them")}{(says is null ? "." : $": {says.Value}.")}",
                "Loosen or change one of those versions in requirements.txt or pyproject.toml until they agree, and push.") { Line = LogText.Quote(pip.Line, pip.Match) };
        }
        if (First(f.Log.Build, PeersClash()) is not { } peers) return null;
        // What npm names: "Found: react@19.0.0", then "peer react@"^18.2.0" from react-dom@18.2.0".
        var wants = First(f.Log.Build, PeerWants());
        var found = wants is not { } w ? null : f.Log.Build.Select(l => PeerFound().Match(l)).FirstOrDefault(m => m.Success && Of(m, "name") == Of(w.Match, "name"));
        return new Finding("peers", FindingLevel.Problem, "Its packages don't fit together",
            wants is { } p && found is not null
                ? $"{Of(p.Match, "by")} works with {Of(p.Match, "name")} {Of(p.Match, "wants")}, and the project has {Of(p.Match, "name")} {Of(found, "version")}. npm doesn't choose for you."
                : "Two packages ask for different versions of the same one, and npm doesn't choose for you.",
            "Update the packages npm names until they agree, and commit package.json with its lock file." + (f.OwnDockerfile ? " Or have the Dockerfile install with --legacy-peer-deps, which lets them differ." : ""))
        {
            Line = LogText.Quote((wants ?? peers).Line, (wants ?? peers).Match), Link = BuildLink(f),
            Fix = InstallWith(f, "npm install --legacy-peer-deps", ", which lets them differ as older npm did"),
        };
    }

    // ---- Another version of the language ----

    private static Finding? OtherNode(DiagnosisFacts f)
    {
        if (First(NotOfPnpm(f.Log.Build), NodeTooOld()) is not { } old || NodeVersions.FromSpec(Of(old.Match, "wants").Trim(), NodeVersions.DefaultMajor) is not { } major) return null;
        var version = N(major);
        if (!f.OwnDockerfile && version == f.BuildSettings.NodeVersion) return null;
        var line = LogText.Quote(old.Line, old.Match);
        Finding Needs(string how) => new("node-version", FindingLevel.Problem, $"It needs Node.js {version}",
            $"It's built with another version of Node.js than the one it asks for ({Of(old.Match, "wants").Trim()}).", how) { Line = line };

        if (f.OwnDockerfile) return Needs($"Change the version in the Dockerfile's FROM line (node:{version}-slim), and push.");
        // The repo's own word on it wins over the setting.
        if (f.Log.Lines.Select(l => RepoWords.NodeFile(l.Text)).FirstOrDefault(n => n is not null) is { } pinned)
            return Needs(pinned == "engines.node" ? $"Change node to {version}.x in package.json's engines, and push." : $"Write {version} in the repo's {pinned}, and push.");
        return Needs($"Set the Node.js version to {version} (Settings › Build and start), or say it in package.json: \"engines\": {{ \"node\": \"{version}.x\" }}.") with
        {
            Link = BuildLink(f),
            Fix = new($"Gitberth uses Node.js {version} for it, {ThenDeploys(f)}.",
                [f.BuiltBy == ImageBuilder.Railpack ? new FixStep.Variable("RAILPACK_NODE_VERSION", version, BuildTime: true) : new FixStep.Node(version)]),
        };
    }

    // pnpm says the same of its own version as of Node's: "Your pnpm version is incompatible with …", then "Expected version: 9.x".
    private static IEnumerable<string> NotOfPnpm(IEnumerable<string> lines)
    {
        var own = false;
        foreach (var line in lines)
        {
            if (line.Contains(" version is incompatible with ", StringComparison.Ordinal)) own = line.StartsWith("Your pnpm version", StringComparison.Ordinal);
            if (!own) yield return line;
        }
    }

    // The language itself is older than the project asks for, or newer: the image's version decides it.
    private static Finding? OldToolchain(DiagnosisFacts f)
    {
        if (First(f.Log.Build, NeedsVersion()) is not { } old) return null;
        var (tool, image, file) = old.Match switch
        {
            var m when m.Groups["dotnet"].Success => (".NET", "mcr.microsoft.com/dotnet/sdk", "TargetFramework in the project file"),
            var m when m.Groups["go"].Success => ("Go", "golang", "the go line of go.mod"),
            var m when m.Groups["php"].Success => ("PHP", "php", "php in composer.json"),
            var m when m.Groups["rust"].Success => ("Rust", "rust", "rust-version in Cargo.toml"),
            var m when m.Groups["ruby"].Success => ("Ruby", "ruby", "the ruby line of the Gemfile"),
            var m when m.Groups["java"].Success => ("Java", "eclipse-temurin", "the Java version of the build (pom.xml or build.gradle)"),
            _ => ("Python", "python", "requires-python in pyproject.toml"),
        };
        var wants = Of(old.Match, "wants").Trim();
        // An image has one version: the first number of what's asked for (">=3.13" is 3.13).
        var version = Numbered().Match(wants).Value;
        return new Finding("toolchain", FindingLevel.Problem, $"It needs {tool} {version}",
            $"The project asks for {tool} {wants}, and the image it's built in has another version.",
            f.OwnDockerfile ? $"Build it on that version in the Dockerfile's FROM line ({image}:{version}{(tool == ".NET" ? ", and aspnet for the image it runs in" : "")}), or change {file}."
                : $"Change {file} to a version the image has, or add a Dockerfile to the repo that starts from {image}:{version}.") { Line = LogText.Quote(old.Line, old.Match) };
    }

    // ---- What the image lacks ----

    private static Finding? NoGit(DiagnosisFacts f) => First(f.Log.Build, GitMissing()) is not { } none ? null
        : new Finding("no-git", FindingLevel.Problem, "Its install needs git, which the image doesn't have",
            "One of its packages comes straight from a git repository, and the image it's built in has no git to fetch it with.",
            AddToImage(f, "git", "git ca-certificates") + " Or use a published version of that package.")
        {
            Line = LogText.Quote(none.Line, none.Match), Link = PackagesLink(f), Fix = InstallAfter(f, "git ca-certificates", "git") ?? RailpackWith(f, "git ca-certificates", "git"),
        };

    // A package that's compiled as it's installed.
    private static Finding? NoCompiler(DiagnosisFacts f)
    {
        if (First(f.Log.Build, CompilerMissing()) is not { } none) return null;
        // The package that failed, when the tool names it; else the last one it began before that.
        var package = (f.Log.Build.Select(l => Installing().Match(l)).FirstOrDefault(m => m.Groups["failed"].Success)
            ?? f.Log.Build.TakeWhile(l => l != none.Line).Select(l => Installing().Match(l)).LastOrDefault(m => m.Success)) is { } m ? Of(m, "name") : "";
        var postgres = none.Match.Groups["postgres"].Success || package is "pg" or "psycopg2";
        var (alpine, debian) = none.Match.Groups["node"].Success ? ("python3 make g++", "python3 make g++")
            : postgres ? ("build-base postgresql-dev", "build-essential libpq-dev") : package == "mysql2" ? ("build-base mariadb-dev", "build-essential default-libmysqlclient-dev") : ("build-base", "build-essential");
        return new Finding("native-build", FindingLevel.Problem, $"{(package.Length > 0 ? package : "One of its packages")} has to be compiled, and the image has nothing to do it with",
            "It has no ready-made version for this image, so the install compiles it, and the image it's built in lacks a tool or library for that.",
            AddToImage(f, alpine, debian) + (package == "psycopg2" ? " Or ask for psycopg2-binary instead: it comes ready-made." : ""))
        {
            Line = LogText.Quote(none.Line, none.Match), Link = PackagesLink(f),
            Fix = none.Match.Groups["node"].Success && InstallAfter(f, debian, "Python, make and a C++ compiler") is { } install ? install : RailpackWith(f, debian, "a compiler"),
        };
    }

    private static Finding? NoSystemPackage(DiagnosisFacts f)
    {
        if (First(f.Log.Build, SystemPackage()) is not { } none) return null;
        var name = Of(none.Match, "name");
        var line = LogText.Quote(none.Line, none.Match);
        if (none.Match.Groups["apt"].Success && f.Log.FailedStep is { } step && !step.Contains("update", StringComparison.Ordinal))
            return new Finding("system-package", FindingLevel.Problem, $"apt doesn't know the package {name}",
                "Debian's and Ubuntu's images come without the lists of their packages: apt-get update fetches them, and that line of the Dockerfile doesn't run it.",
                "Put apt-get update && before apt-get install, in the same RUN line.") { Line = line };
        return new Finding("system-package", FindingLevel.Problem, $"There's no system package called {name}",
            "The Dockerfile installs it, and this version of the image's Linux has none by that name.",
            "Look up its name for that Linux (pkgs.alpinelinux.org, packages.debian.org), and correct the Dockerfile. Alpine and Debian often name the same thing differently.") { Line = line };
    }

    private static Finding? NoExtension(DiagnosisFacts f)
    {
        if (First(f.Log.Build, PhpExtension()) is not { } none) return null;
        var name = Of(none.Match, "name");
        return new Finding("php-extension", FindingLevel.Problem, $"It needs PHP's {name} extension",
            $"composer.json, or a package it asks for, needs {name}, and the image's PHP doesn't have it.",
            f.OwnDockerfile ? $"Put RUN docker-php-ext-install {name} before the install in the Dockerfile (some need a system library first: the php image's page on Docker Hub says which)."
                : $"Ask for it in composer.json: \"ext-{name}\": \"*\" under require.") { Line = LogText.Quote(none.Line, none.Match) };
    }

    // npm's lock file names the parts of a package for the computer it was made on, and leaves out the others.
    private static Finding? OtherPlatform(DiagnosisFacts f)
    {
        if (First(f.Log.Said, PlatformPart()) is not { } part) return null;
        var npm = f.Log.FailedStep is { } step && step.Contains("npm ", StringComparison.Ordinal) && !step.Contains("pnpm", StringComparison.Ordinal);
        return new Finding("platform-package", FindingLevel.Problem, $"The part of a package made for Linux is missing",
            $"{Of(part.Match, "name")} is that part. It's left out when the lock file was made on Windows or a Mac by an npm that forgets the others, or when node_modules is copied from there.",
            "On your computer, delete node_modules and package-lock.json, run npm install, and commit the new package-lock.json." + (f.OwnDockerfile ? " Put node_modules in .dockerignore too." : ""))
        {
            Line = LogText.Quote(part.Line, part.Match), Link = BuildLink(f),
            Fix = npm ? InstallWith(f, "rm -f package-lock.json && npm install", ", which works out the parts for Linux") : null,
        };
    }

    // ---- What each tool says ----

    // RUN --mount=type=cache,… npm ci: the command, when it's one install and no more.
    [GeneratedRegex(@"^RUN (?:--\S+ )*(?<command>(?:npm|pnpm|yarn|bun)\b[^&|;]*)$")]
    private static partial Regex InstallStep();

    // No project to install or build, as npm, pnpm, bun, pip, .NET, Go, Composer, Bundler, Cargo and Maven say it.
    [GeneratedRegex("""
        ENOENT:\ no\ such\ file\ or\ directory,\ open\ '(?<file>[^']*\bpackage\.json)'
        | ERR_PNPM_NO_PKG_MANIFEST
        | Bun\ could\ not\ find\ a\ package\.json
        | Couldn't\ find\ a\ package\.json\ file\ in
        | Could\ not\ open\ requirements\ file:\ .*No\ such\ file\ or\ directory:\ '(?<file>[^']+)'
        | (?<dotnet>\berror\ MSB1003:|\berror\ MSB1009:)
        | ^go:\ (?<file>go\.mod)\ file\ not\ found
        | Composer\ could\ not\ find\ a\ (?<file>composer\.json)
        | ^Could\ not\ locate\ (?<file>Gemfile)
        | ^error:\ could\ not\ find\ `(?<file>Cargo\.toml)`
        | (?<maven>there\ is\ no\ POM\ in\ this\ directory)
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NoManifest();

    [GeneratedRegex(@"\bnpm (?:ERR!|error) JSON\.parse |\bERR_PNPM_JSON_PARSE\b")]
    private static partial Regex NotJson();

    [GeneratedRegex("""
        (?<pnpm>ERR_PNPM_OUTDATED_LOCKFILE)
        | (?<yarn>Your\ lockfile\ needs\ to\ be\ updated)
        | (?<berry>The\ lockfile\ would\ have\ been\ modified\ by\ this\ install)
        | (?<bun>lockfile\ had\ changes,\ but\ lockfile\ is\ frozen)
        | `npm\ ci`\ can\ only\ install\ packages\ when\ your\ package\.json\ and
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex LockBehind();

    [GeneratedRegex("(?<pnpm>ERR_PNPM_NO_LOCKFILE)|(?<berry>The lockfile would have been created by this install)|`npm ci` command can only install with an existing package-lock\\.json")]
    private static partial Regex NoLock();

    [GeneratedRegex("""
        (?<go>missing\ go\.sum\ entry|updates\ to\ go\.(?:mod|sum)\ needed)
        | (?<cargo>the\ lock\ file\ \S+\ needs\ to\ be\ updated\ but\ --locked)
        | (?<poetry>pyproject\.toml\ changed\ significantly\ since\ poetry\.lock)
        | (?<uv>The\ lockfile\ at\ `uv\.lock`\ needs\ to\ be\ updated|(?<none>Unable\ to\ find\ lockfile\ at\ `uv\.lock`))
        | (?<composer>Required\ package\ "[^"]+"\ is\ not\ present\ in\ the\ lock\ file)
        | (?<platform>Your\ bundle\ only\ supports\ platforms)
        | (?<nuget>\berror\ NU1004:)
        | The\ dependencies\ in\ your\ gemfile\ changed,\ but\ the\ lockfile\ can't\ be\ updated
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex OtherLock();

    // A package its registry doesn't have. js is npm's, pnpm's, yarn's and bun's; a version when it's only that one that isn't there.
    [GeneratedRegex("""
        \bnpm\ (?:ERR!|error)\ 404\s+(?:The\ requested\ resource\ )?'(?<js>@?[^'@]+)@[^']*'\ (?:is\ not\ in|could\ not\ be\ found)
        | \bnpm\ (?:ERR!|error)\ notarget\ No\ matching\ version\ found\ for\ (?<js>@?[^@\s]+)@(?<version>\S+)
        | ERR_PNPM_FETCH_404\s+GET\ https?://[^/\s]+/(?:\S*?/)?(?<js>(?:@[^/\s]+(?:/|%2[fF]))?[^/\s:]+):\ Not\ Found
        | ERR_PNPM_NO_MATCHING_VERSION\s+No\ matching\ version\ found\ for\ (?<js>@?[^@\s]+)@(?<version>\S+)
        | ^error\ Error:\ https?://[^/\s]+/(?:\S*?/)?(?<js>(?:@[^/\s]+(?:/|%2[fF]))?[^/\s:]+):\ Not\ found
        | ^error\ Couldn't\ find\ package\ "(?<js>@?[^"@]+)
        | ^error\ Couldn't\ find\ any\ versions\ for\ "(?<js>[^"]+)"\ that\ matches\ "(?<version>[^"]+)"
        | \bYN0035:[^\w@]*(?<js>@?[^@\s]+)@\S+:\ Package\ not\ found
        | \bYN0082:[^\w@]*(?<js>@?[^@\s]+)@(?:npm:)?(?<version>[^\s:]+):\ No\ candidates\ found
        | ^error:\ No\ version\ matching\ "(?<version>[^"]+)"\ found\ for\ specifier\ "(?<js>[^"]+)"
        | ^error:\ (?<js>@?[^@\s]+)@\S+\ failed\ to\ resolve
        | (?<pip>No\ matching\ distribution\ found\ for)\ (?<name>[A-Za-z0-9][\w.-]*)(?:\[[^\]]*\])?(?<version>[=<>!~]=?\S+)?
        | \berror\ NU1101:\ Unable\ to\ find\ package\ (?<name>[\w.-]+)\.[ ]
        | \berror\ NU1102:\ Unable\ to\ find\ package\ (?<name>[\w.-]+)\ with\ version\ \((?<version>[^)]+)\)
        | (?<composer>Root\ composer\.json\ requires)\ (?<name>[\w.-]+/[\w.-]+)[^,]*,\ it\ could\ not\ be\ found\ in\ any\ version
        | (?<composer>Root\ composer\.json\ requires)\ (?<name>[\w.-]+/[\w.-]+)\ (?<version>[^,]+),\ found\ .*\bnot\ match\ the\ constraint
        | (?<gem>Could\ not\ find\ gem)\ '(?<name>[\w.-]+)(?:\ \((?<version>[^)]+)\))?'\ in[ ]
        | (?<cargo>no\ matching\ package\ named)\ `(?<name>[^`]+)`\ found
        | (?<cargo>failed\ to\ select\ a\ version\ for\ the\ requirement)\ `(?<name>[\w-]+)\ =\ "(?<version>[^"]+)"
        | (?<java>Could\ not\ find\ artifact)\ (?<name>[\w.-]+:[\w.-]+):\S*\ in[ ]
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Unpublished();

    // npm warns with the same word about what it settled by itself: npm warn ERESOLVE overriding peer dependency.
    [GeneratedRegex(@"\bnpm (?:ERR!|error)(?: code)? ERESOLVE\b")]
    private static partial Regex PeersClash();

    [GeneratedRegex("""\bnpm (?:ERR!|error)\s+peer (?<name>@?[^@\s]+)@"(?<wants>[^"]+)" from (?<by>@?[^@\s]+@\S+)""")]
    private static partial Regex PeerWants();

    [GeneratedRegex(@"\bnpm (?:ERR!|error) Found: (?<name>@?[^@\s]+)@(?<version>\S+)")]
    private static partial Regex PeerFound();

    [GeneratedRegex("^ERROR: Cannot install (?<packages>.+) because these package versions have conflicting dependencies")]
    private static partial Regex PipClash();

    // Under pip's "The conflict is caused by:": flask 3.0.0 depends on Werkzeug>=3.0.0.
    [GeneratedRegex(@"^[\w.\[\]-]+ \S+ depends on \S+$")]
    private static partial Regex PipWants();

    [GeneratedRegex("""
        Node\.js\ version\ "?(?<wants>[^"\s][^"]{0,40}?)"?\ is\ required
        | requires\ Node\.js\ (?<wants>(?:>=?\s*)?\d+(?:\.\d+)*\+?)
        | The\ engine\ "node"\ is\ incompatible\ with\ this\ module\.\ Expected\ version\ "(?<wants>[^"]+)"
        | \bnotsup\ Required:\ \{[^}]*"node":"(?<wants>[^"]+)"
        | ^Expected\ version:\ (?<wants>\S.*)
        | (?:Vite\ requires|a\ minimum)\ Node\.js\ version\ (?:of\ )?(?:either\ )?v?(?<wants>\d+(?:\.\d+)*)
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NodeTooOld();

    // .NET's, Go's, Composer's, pip's, Poetry's and uv's, Cargo's, Bundler's, and javac's.
    [GeneratedRegex("""
        (?<dotnet>\berror\ NETSDK1045:).*\ targeting\ \.NET\ (?:Core\ |Standard\ )?(?<wants>\d+(?:\.\d+)*)
        | (?<go>go\.mod\ requires\ go)\ >=\ (?<wants>\d[\w.]*)
        | \brequires\ (?<php>php)\ (?<wants>.+?)\ but\ your\ php\ version
        | \brequires\ a\ different\ Python:\ \S+\ not\ in\ '(?<wants>[^']+)'
        | No\ interpreter\ found\ for\ Python\ (?<wants>\S+)
        | \bPython\ version\ \(?[\d.]+\)?\ is\ not\ (?:allowed|supported)\ by\ the\ project\ \((?<wants>[^)]+)\)
        | \brequires\ (?<rust>rustc)\ (?<wants>\d+(?:\.\d+)*)
        | (?<ruby>Your\ Ruby\ version\ is)\ \S+,\ but\ your\ Gemfile\ specified\ (?<wants>.+)
        | (?<java>release\ version|invalid\ target\ release:)\ (?<wants>\d+)(?:\ not\ supported|$)
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NeedsVersion();

    [GeneratedRegex(@"\d+(?:\.\d+)*")]
    private static partial Regex Numbered();

    [GeneratedRegex("""\bsyscall spawn git$|spawn git ENOENT|Couldn't find the binary git|Cannot find command 'git'|exec: "git": executable file not found|\bsh: (?:\d+: |line \d+: )?git: (?:command )?not found""")]
    private static partial Regex GitMissing();

    // node-gyp's first need is Python, then make and a compiler; pip's, Bundler's, Cargo's and cgo's is the compiler itself.
    [GeneratedRegex("""
        (?<node>gyp\ ERR!\ find\ Python\ Python\ is\ not\ set|gyp\ ERR!\ stack\ Error:\ not\ found:\ make|Unable\ to\ detect\ compiler\ type)
        | (?<postgres>pg_config\ executable\ not\ found|Can't\ find\ the\ 'libpq-fe\.h'\ header)
        | No\ such\ file\ or\ directory:\ '(?:gcc|cc|g\+\+|c\+\+)'
        | \bcommand\ '(?:gcc|cc|g\+\+|x86_64-linux-gnu-gcc)'\ failed:\ No\ such\ file
        | Failed\ to\ build\ gem\ native\ extension
        | linker\ `cc`\ not\ found
        | exec:\ "(?:gcc|cc)":\ executable\ file\ not\ found
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CompilerMissing();

    // The package being installed as it says that: "npm error path /app/node_modules/better-sqlite3", "Collecting psycopg2==2.9.9",
    // "Installing pg 1.5.6 with native extensions", "ERROR: Failed building wheel for regex".
    [GeneratedRegex("""
        (?<failed>^npm\ (?:ERR!|error)\ path)\ \S*/node_modules/(?<name>(?:@[^/\s]+/)?[^/\s]+)$
        | (?<failed>\bFailed\ building\ wheel\ for)\ (?<name>[\w.-]+)
        | (?<failed>^An\ error\ occurred\ while\ installing)\ (?<name>\S+)[ ]
        | ^Installing\ (?<name>\S+)\ \S+\ with\ native\ extensions
        | ^Collecting\ (?<name>[A-Za-z0-9][\w.-]*)
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Installing();

    // apk's, under "unable to select packages:", and apt's.
    [GeneratedRegex(@"^(?<name>[\w.+-]+) \(no such package\)|^(?<apt>E: Unable to locate package) (?<name>\S+)|^(?<apt>E: Package) '(?<name>[^']+)' has no installation candidate")]
    private static partial Regex SystemPackage();

    [GeneratedRegex(@"requires PHP extension ext-(?<name>[\w-]+)|requires ext-(?<name>[\w-]+) .{0,20}-> it is missing from your system")]
    private static partial Regex PhpExtension();

    // The part of a package that's made for one kind of computer: @rollup/rollup-linux-x64-gnu, lightningcss.linux-x64-gnu.node.
    [GeneratedRegex("""
        Cannot\ find\ (?:module|native\ binding)[^@\w./]*(?<name>[@\w./-]*\blinux(?:musl)?-(?:x64|arm64)[\w-]*(?:\.node)?)
        | The\ package\ "(?<name>@esbuild/[\w-]+)"\ could\ not\ be\ found
        | Could\ not\ load\ the\ "(?<name>sharp)"\ module\ using\ the\ linux
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex PlatformPart();
}
