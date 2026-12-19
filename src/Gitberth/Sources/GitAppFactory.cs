using Gitberth.Apps;
using Gitberth.Components.NewApp;
using Gitberth.Components.Shared.Network;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Services;

namespace Gitberth.Sources;

/// <summary>What kind of refusal a repo's app met: the request itself, something that isn't there, or the repo's state.</summary>
public enum GitAppRefusal { Invalid, NotFound, Conflict }

/// <summary>
/// Why a repo's app wasn't made, in words for the person who asked: a URL that can't be read, a branch or folder that
/// isn't there, a setting that can't be. Nothing was made. create_app says it as its own error; Move in as a step's.
/// </summary>
public sealed class GitAppException(string message, GitAppRefusal kind = GitAppRefusal.Invalid) : Exception(message)
{
    public GitAppRefusal Kind { get; } = kind;
}

/// <summary>A variable a new Git app starts with: secret as it says, else when its name or value looks it.</summary>
public sealed record GitAppVariable(string Key, string Value, bool? Secret = null, bool BuildTime = false, EnvScope Scope = EnvScope.All);

/// <summary>A volume a new Git app starts with: its short name (gb-&lt;app&gt;-&lt;name&gt;) and where it's mounted.</summary>
public sealed record GitAppVolume(string Name, string Target);

/// <summary>
/// A Git app to make: the repo and what create_app's arguments say, and what Move in brings from the host it came from
/// (its build settings, variables with their scopes, volumes, limits, health path, build filters, where it came from).
/// </summary>
public sealed record GitAppRequest
{
    public string? Name { get; init; }
    /// <summary>The repository's URL, or a link to a branch or folder of it.</summary>
    public string? Url { get; init; }
    public string? Branch { get; init; }
    public string? Subdirectory { get; init; }
    /// <summary>True: with the repo's Compose file; false: one container; null: as New app chooses.</summary>
    public bool? UseCompose { get; init; }
    /// <summary>Railpack builds it, whatever Gitberth detects.</summary>
    public bool AlwaysRailpack { get; init; }
    public string? WebService { get; init; }
    /// <summary>Its variables: they replace a suggested one of the same name, and one given before in the same scope.</summary>
    public IReadOnlyList<GitAppVariable> Variables { get; init; } = [];
    /// <summary>How the host it moves in from built it: the analysis uses them, and the app keeps them.</summary>
    public BuildSettings? Build { get; init; }
    /// <summary>
    /// Queue its first deploy once it's made (create_app); Move in deploys at the end, after its data is copied. Made without
    /// it, the commit it was made from is left to its maker: the repo watcher doesn't deploy it by itself meanwhile.
    /// </summary>
    public bool Deploy { get; init; } = true;
    /// <summary>
    /// It answers web requests (a site, a web app): its port is on the LAN and is its web port. False for a worker: the
    /// port detection found stays inside the container, and nothing reaches it from outside.
    /// </summary>
    public bool Web { get; init; } = true;
    /// <summary>The port its host sent traffic to, in place of the one detection finds.</summary>
    public int? Port { get; init; }
    public string? HealthPath { get; init; }
    public bool AutoDeploy { get; init; } = true;
    public string? WatchPaths { get; init; }
    public string? IgnoredPaths { get; init; }
    public int? MemoryMb { get; init; }
    public double? Cpus { get; init; }
    public IReadOnlyList<GitAppVolume> Volumes { get; init; } = [];
    public MoveIn.MovedFrom? MovedFrom { get; init; }
}

/// <summary>The app made: its row, name, key and network name, its first deploy when one was queued, and what detection made of it.</summary>
/// <param name="Starter">Gitberth couldn't tell how to build it, and Railpack was asked too: it got the Starter Dockerfile to edit.</param>
/// <param name="Notes">What's worth saying about how it was made (a command set in place of its Dockerfile's).</param>
public sealed record GitAppMade(int AppId, string Name, string? Key, string Slug, int? DeploymentId, bool Compose, bool Starter, DetectionResult Detection,
    IReadOnlyList<string> Notes);

/// <summary>
/// Makes an app from a repo, as create_app always has: the URL read (any Git host), its branches asked, the branch cloned,
/// the app found and analyzed, Railpack asked where New app would ask it, the repo's Compose file used where New app would
/// use it, its ports and suggested variables, everything checked, then the app saved (and, asked, its first deploy
/// queued). create_app and Move in both make apps through it, so they come out the same. A refusal is a
/// <see cref="GitAppException"/>: nothing was made.
/// </summary>
public sealed class GitAppFactory(AppService apps, AppActions actions, AppCatalog catalog, GitClient git, ProjectAnalyzer analyzer, RepoVariables repoVariables,
    GitberthOptions options, GitLabApi? gitLab = null, Railpack.IRailpackPlanner? railpack = null, GitHostStore? gitHosts = null)
{
    private static readonly Railpack.NoRailpack NoPlanner = new();

    public async Task<GitAppMade> CreateAsync(GitAppRequest request, CancellationToken ct = default)
    {
        if (request.AlwaysRailpack && request.UseCompose == true)
            throw new GitAppException("build railpack builds one container: leave use_compose out, or set it to false.");
        var (repo, remote) = await ReadRepoAsync(request.Url, null, ct);
        if (remote.Branches.Count == 0) throw new GitAppException("This repository has no branches yet. Push a commit first.", GitAppRefusal.Conflict);
        var branch = request.Branch;
        var chosenBranch = branch?.Trim() is { Length: > 0 } b ? b : remote.DefaultBranch ?? remote.Branches[0].Name;
        var sub = request.Subdirectory;
        if (repo.TreeOf is { } tree && GitHubRepoRef.ResolveTreePath(tree, remote.Branches.Select(x => x.Name)) is { } resolved)
        {
            if (branch is null) chosenBranch = resolved.Branch;
            sub ??= resolved.Subdirectory;
        }
        if (remote.Branches.All(x => x.Name != chosenBranch)) throw new GitAppException($"The repository has no branch {chosenBranch}.", GitAppRefusal.NotFound);
        var dir = Path.Combine(options.WorkDir, "analyze-" + Guid.NewGuid().ToString("N"));
        try
        {
            await git.CloneAsync(repo, chosenBranch, dir, null, ct);
            var candidates = await Task.Run(() => analyzer.FindApps(dir), ct);
            string? hint = null;
            if (string.IsNullOrEmpty(sub) && candidates.Count > 0)
                (sub, hint) = (candidates[0].Dir.Length == 0 ? null : candidates[0].Dir, candidates[0].Hint);
            if (ProjectAnalyzer.NormalizeDir(sub) is not { } folderName) throw new GitAppException($"The subfolder '{sub}' isn't inside the repo.");
            if (folderName.Length > 0 && !Directory.Exists(Path.Combine(dir, folderName.Replace('/', Path.DirectorySeparatorChar))))
                throw new GitAppException($"The subfolder '{folderName}' doesn't exist on {chosenBranch}.", GitAppRefusal.NotFound);
            var build = request.Build;
            var detection = await Task.Run(() => analyzer.Analyze(dir, new AnalyzeOptions(hint, AppDir: folderName, Build: build)), ct);
            if (detection.SettingsProblem is { } settingsProblem) throw new GitAppException(settingsProblem);
            hint = detection.SelectedProject ?? hint;
            var folder = folderName.Length == 0 ? dir : Path.Combine(dir, folderName.Replace('/', Path.DirectorySeparatorChar));
            var composeFiles = ComposeFiles.Find(folder).Where(f => !ComposeTransform.LinksOut(dir, Path.Combine(folder, f))).ToList();
            var composeFile = composeFiles.FirstOrDefault();
            var composeText = composeFile is null ? null : await File.ReadAllTextAsync(Path.Combine(folder, composeFile), ct);
            var composeInfo = composeText is null ? null : ComposeFiles.Read(composeText);
            var useIt = !request.AlwaysRailpack && (request.UseCompose ?? (composeInfo is { } found && GitSource.PreferCompose(found, detection.Kind != ProjectKind.Unknown)));
            if (useIt && composeInfo is null) throw new GitAppException("The repo's folder has no Compose file: leave use_compose out to build it.");
            // Railpack, as New app has it: always when asked (or the repo's railpack.json says how Railway's builder makes it),
            // and for a project Gitberth doesn't know.
            var (chosen, mode, triedRailpack) = useIt ? (detection, DockerfileMode.Auto, false)
                : await ChooseBuilderAsync(railpack ?? NoPlanner, request.AlwaysRailpack, detection, dir, folderName, folder, PlanValues(request.Variables), ct);
            detection = chosen;
            var custom = !useIt && detection.Kind == ProjectKind.Unknown;
            var notes = new List<string>();
            var model = new AppSettingsModel
            {
                Name = string.IsNullOrWhiteSpace(request.Name) ? folderName.Length == 0 ? repo.Name : $"{repo.Name}-{folderName.Split('/')[^1]}" : request.Name.Trim(),
                Branch = chosenBranch,
                Subdirectory = folderName.Length == 0 ? null : folderName,
                ProjectHint = hint,
                DockerfileMode = custom ? DockerfileMode.Custom : mode,
                CustomDockerfile = custom ? detection.Dockerfile ?? DockerfileTemplates.Starter : null,
                Build = build is { IsEmpty: false } ? build : null,
                MovedFrom = request.MovedFrom,
                HealthCheckPath = string.IsNullOrWhiteSpace(request.HealthPath) ? null : request.HealthPath.Trim(),
                AutoDeploy = request.AutoDeploy,
                WatchPaths = request.WatchPaths,
                IgnoredPaths = request.IgnoredPaths,
                MemoryLimitMb = request.MemoryMb,
                CpuLimit = request.Cpus,
            };
            // A repo's own Dockerfile wins over a host's start command and process (the analysis doesn't apply them to it):
            // the app runs that command in place of the Dockerfile's, as its Settings › Command would.
            if (!useIt && detection.Kind == ProjectKind.Dockerfile && build is { } settings && (settings.StartCommand is not null || settings.Process is not null))
            {
                var (start, _, problem) = ProjectAnalyzer.StartFor(folder, folderName, settings.Normalized());
                if (start is not null)
                {
                    model.Command = ["sh", "-c", start];
                    notes.Add($"Its repo's own Dockerfile builds it, so it starts with {Security.Masking.Text(start)} (Settings › Command) in place of that Dockerfile's command.");
                }
                else if (problem is not null) notes.Add(problem);
            }
            foreach (var volume in request.Volumes)
                model.Volumes.Add(new VolumeRow { Source = volume.Name, Target = volume.Target });
            // A Bitbucket secured variable reaches no app (its value can't be read), so the app keeps the suggested value for it.
            var inGitHub = (await repoVariables.GetAsync(repo.AppOwner, repo.AppRepo, ct)).Variables.Where(v => !v.Secured).Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var suggested = new HashSet<EnvRow>();
            if (useIt && composeInfo is { } info)
            {
                var web = !string.IsNullOrWhiteSpace(request.WebService) ? request.WebService.Trim() : ComposeFiles.PickWeb(info.Services)?.Service ?? info.Services[0].Name;
                (model.ComposeFile, model.WebService) = (composeFile, web);
                model.Ports = (await ComposePortsAsync(info, web, ct)).ToList();
                foreach (var v in info.Variables)
                    model.Env.Add(new EnvRow { Key = v.Name, Value = "", IsSecret = Security.Masking.IsSecret(v.Name, "") });
                if (ComposeApps.Problems(composeText!, web) is { Count: > 0 } composeProblems) throw new GitAppException(string.Join(" ", composeProblems));
            }
            else
            {
                var rules = new List<PortRule>();
                var port = request.Port ?? detection.ContainerPort;
                // A worker's port stays inside its container: nothing outside reaches it, and it isn't a web port.
                if (port is int p) rules.Add(request.Web ? new PortRule(p, "tcp", PortAccess.Lan, await SuggestAsync(p, ct)) : new PortRule(p, "tcp", PortAccess.Internal));
                model.Ports = ContainerPortsDraft.ForNew(rules, request.Web ? port : null).ToPortRows().ToList();
                foreach (var s in detection.EnvSuggestions)
                {
                    var row = new EnvRow { Key = s.Key, Value = inGitHub.Contains(s.Key) ? "" : s.Value, IsSecret = s.IsSecret, BuildTime = s.BuildTime };
                    model.Env.Add(row);
                    suggested.Add(row);
                }
            }
            foreach (var v in request.Variables)
            {
                var key = v.Key.Trim();
                if (key.Length == 0) throw new GitAppException("A variable needs a name.");
                // A suggested one goes whatever its scope: the host's value is the app's.
                model.Env.RemoveAll(r => r.Key == key && (r.Scope == v.Scope || suggested.Contains(r)));
                model.Env.Add(new EnvRow { Key = key, Value = v.Value, IsSecret = SecretOf(v, key), BuildTime = v.BuildTime, Scope = v.Scope });
            }
            var portProblems = await apps.ValidatePortsAsync(null, model.Ports, ct: ct);
            var all = await apps.ValidateAsync(null, model, ct);
            if (BuildFilters.Problem(model.WatchPaths, "Watch paths") is { } watchProblem) all.Add(watchProblem);
            if (BuildFilters.Problem(model.IgnoredPaths, "Ignored paths") is { } ignoredProblem) all.Add(ignoredProblem);
            if (all.Count > 0 || portProblems.Count > 0)
                throw new GitAppException(string.Join(" ", all.Concat(portProblems.Select(p => p.Message)).Distinct()));
            var appId = await apps.CreateAsync(repo, model, detection, ct);
            // Made without its first deploy (Move in deploys it last, once its data is in): the commit it was made from isn't the
            // repo watcher's to deploy by itself meanwhile.
            if (!request.Deploy && remote.Branches.FirstOrDefault(x => x.Name == chosenBranch)?.Sha is { Length: > 0 } madeFrom)
                await apps.LeaveToMakerAsync(appId, madeFrom, ct);
            int? deployment = request.Deploy ? await actions.DeployAsync(appId, DeployTrigger.Created, ct) : null;
            var key2 = await catalog.KeyForIdAsync(appId, ct);
            var slug = (await apps.GetAsync(appId, ct))?.Slug ?? AppService.Slugify(model.Name);
            return new GitAppMade(appId, model.Name, key2, slug, deployment, useIt, custom && triedRailpack, detection, notes);
        }
        finally
        {
            DeployPaths.TryDeleteDirectory(dir);
        }
    }

    /// <summary>
    /// The repo a URL names, read as making its app reads it: the URL taken as any repository's (github.com, Gitberth's
    /// GitLab, a Forgejo or Gitea instance or Bitbucket in Settings › Git hosts, any other Git server over https or ssh),
    /// then its branches listed with the sign-in saved for its host, or with <paramref name="token"/> in place of GitHub's
    /// or GitLab's, to try one before it's saved. Move in's review reads each repo this way before anything is made.
    /// </summary>
    /// <exception cref="GitAppException">The URL isn't a repository's Gitberth can read.</exception>
    /// <exception cref="GitException">git couldn't read the repo: why, with how its host said no when it did.</exception>
    public async Task<(RepoRef Repo, RemoteInfo Remote)> ReadRepoAsync(string? url, string? token = null, CancellationToken ct = default)
    {
        var instance = gitLab is null ? GitLabRepoRef.DefaultInstance : await gitLab.InstanceAsync(ct);
        var hostList = gitHosts is null ? [] : await gitHosts.ListAsync(ct);
        if (!RepoUrls.TryParse(url, instance, hostList, out var repo, out var parseError) || repo is null)
            throw new GitAppException(parseError ?? "Give the repo's URL, like https://github.com/owner/repo, https://gitlab.com/group/project or any Git URL.");
        return (repo, token is null ? await git.LsRemoteAsync(repo, ct) : await git.LsRemoteWithAsync(repo, token, ct));
    }

    /// <summary>
    /// How a repo's app is built, as New app chooses it. Always Railpack when asked, or when the app's folder has a
    /// railpack.json (and no Dockerfile of the repo's builds it): Railpack must plan it, or the app isn't made. For a project
    /// Gitberth doesn't know, Railpack is asked too: its plan gives the app's card and port (8080), and if it can't plan it
    /// either the app gets the Starter Dockerfile, as before. The analyzer's variables to suggest are kept either way.
    /// </summary>
    /// <returns>The detection to create the app with, its Build, and whether Railpack was asked.</returns>
    /// <exception cref="GitAppException">Railpack had to plan it and couldn't.</exception>
    public static async Task<(DetectionResult Detection, DockerfileMode Mode, bool Tried)> ChooseBuilderAsync(Railpack.IRailpackPlanner planner, bool alwaysRailpack,
        DetectionResult detection, string dir, string appDir, string folder, IReadOnlyList<Docker.EnvValue> env, CancellationToken ct)
    {
        var chosen = alwaysRailpack || Railpack.RailpackProviders.Suggested(folder, detection);
        if (!chosen && !detection.Unrecognized) return (detection, DockerfileMode.Auto, false);
        var plan = await planner.PlanAsync(new Railpack.RailpackPlanRequest(dir, appDir, env, HasStartCommand: false, Previous: []), null, ct);
        if (!plan.Ok)
        {
            if (chosen) throw new GitAppException(plan.Error ?? Railpack.RailpackText.NotInstalled);
            return (detection, DockerfileMode.Auto, true);
        }
        // Gitberth's detected port stays when Railpack is chosen; a project Gitberth doesn't know gets Railpack's 8080.
        var card = Railpack.RailpackDetection.ToDetection(plan, appDir, folder, chosen ? detection.ContainerPort : null, fallback: !chosen);
        card.EnvSuggestions.AddRange(detection.EnvSuggestions);
        return (card, chosen ? DockerfileMode.Railpack : DockerfileMode.Auto, true);
    }

    // The values Railpack plans with: the build-time ones given, RAILPACK_ ones always.
    private static List<Docker.EnvValue> PlanValues(IReadOnlyList<GitAppVariable> env) =>
        env.Where(v => v.Key.Trim() is { Length: > 0 } key && (v.BuildTime || EnvRules.IsRailpackKey(key)) && v.Value.Length > 0)
            .Select(v => new Docker.EnvValue(v.Key.Trim(), v.Value, SecretOf(v, v.Key.Trim())))
            .ToList();

    // A variable is secret as it says, else when it looks it; a RAILPACK_ one by its value without its $NAME references
    // (RailpackSettings), so one that names a secret isn't refused.
    private static bool SecretOf(GitAppVariable v, string key) =>
        v.Secret ?? (EnvRules.IsRailpackKey(key) ? Railpack.RailpackSettings.LooksSecret(key, v.Value) : Security.Masking.IsSecret(key, v.Value));

    // The web service's ports as New app's Compose path proposes them.
    private async Task<IReadOnlyList<PortRow>> ComposePortsAsync(ComposeFileInfo info, string web, CancellationToken ct)
    {
        if (info.Service(web) is not { } service) return [];
        var port = ComposeFiles.WebPortOf(service);
        var rules = new List<PortRule>();
        foreach (var p in service.Ports.DistinctBy(p => (p.Target, p.Protocol)))
            rules.Add(p.Published is int published
                ? new PortRule(p.Target, p.Protocol, PortAccess.Lan, await SuggestAsync(published, ct))
                : new PortRule(p.Target, p.Protocol, p.Target == port ? PortAccess.Lan : PortAccess.Internal, p.Target == port ? await SuggestAsync(p.Target, ct) : null));
        if (port is int webPort && rules.All(r => r.ContainerPort != webPort)) rules.Insert(0, new PortRule(webPort, "tcp", PortAccess.Lan, await SuggestAsync(webPort, ct)));
        return ContainerPortsDraft.ForNew(rules.OrderBy(r => r.ContainerPort == port ? 0 : 1).ToList(), port).ToPortRows();
    }

    private async Task<int?> SuggestAsync(int port, CancellationToken ct)
    {
        try
        {
            return await apps.SuggestHostPortAsync(port, "tcp", null, [], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}
