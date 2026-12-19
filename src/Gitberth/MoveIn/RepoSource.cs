using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Git;
using Gitberth.MoveIn.Files;
using Gitberth.Services;

namespace Gitberth.MoveIn;

/// <summary>
/// A repository (Move in's seventh card): no host, no token. The owner pastes a repo's URL (any Git host New app takes,
/// read the way New app and create_app read it: <see cref="RepoUrls"/>, ls-remote, the branch picked, a clone), and
/// Gitberth reads the host files at its root with the readers in MoveIn/Files (<see cref="Readers"/>) into one project:
/// render.yaml's every service (a Blueprint), fly.toml's process groups, the Procfile's processes with app.json's variables
/// and add-ons, netlify.toml's site, vercel.json's app. Each service's code is that repo, on that branch, in the folder its
/// file names (render.yaml's rootDir, netlify.toml's base); variables a file declares without a value are typed on the
/// review, ones a host would have generated get a random value made here. Then the same review and the same mover as any
/// host's.
/// </summary>
/// <remarks><see cref="HostAccess.Token"/> holds the repo's URL (kept as a token is, never logged: it may carry a password) and <see cref="HostAccess.Team"/> the branch.</remarks>
public sealed class RepoSource(GitClient git, GitberthOptions options, GitLabApi? gitLab = null, GitHostStore? gitHosts = null) : IMoveSource
{
    public HostKind Host => HostKind.Repo;

    public string Name => "A repository";

    public string? TokenPage => null;

    public string TokenHelp =>
        "Paste the repository's URL: github.com, your GitLab, a Forgejo, Gitea or Bitbucket host, or any Git server. Gitberth reads the host files at its root " +
        "(render.yaml, fly.toml, Procfile and app.json, netlify.toml, vercel.json) from the branch you pick. Nothing to sign in to: the repo is read as New app reads it.";

    /// <summary>The largest host file read; a bigger one is left out.</summary>
    private const int MaxBytes = 256 * 1024;

    /// <summary>
    /// One kind of host file: its names at the repo's root (the reader runs when any is there), what reads them into Move
    /// in's model, and whether a service keeps a repo its file names (render.yaml's repo: says where that service's code is)
    /// rather than the one read.
    /// </summary>
    internal sealed record RepoReader(string[] Names, Func<string, IReadOnlyDictionary<string, string>, HostFiles> Read, bool OwnRepos = false);

    /// <summary>
    /// The host files A repository reads, in the order they're tried. An app a later one describes in a folder an earlier
    /// one already has an app in is the same app, described twice: it isn't added again (a note says so).
    /// </summary>
    internal static readonly IReadOnlyList<RepoReader> Readers =
    [
        // A Render Blueprint: every service, its databases and env groups.
        new(["render.yaml"], (_, f) => RenderFiles.Read(f["render.yaml"]), OwnRepos: true),
        // Fly.io: fly.toml's app, an app per process group, its port, checks, variables, volumes and release command.
        new(["fly.toml"], (name, f) => FlyFiles.Read(name, f["fly.toml"])),
        // Heroku: the Procfile's processes, app.json's variables, add-ons and formation (heroku.yml only noted).
        new(["Procfile", "app.json", "heroku.yml"], (name, f) => HerokuFiles.Read(name, f.GetValueOrDefault("Procfile"), f.GetValueOrDefault("app.json"), f.GetValueOrDefault("heroku.yml"))),
        // Netlify: netlify.toml's site (its base folder, build, variables, plugins), its routing checked with _redirects and _headers.
        new(["netlify.toml"], (name, f) => NetlifyFiles.Read(name, f["netlify.toml"], f.GetValueOrDefault("_redirects"), f.GetValueOrDefault("_headers"))),
        // Vercel: vercel.json's app (everything else in it is read at every deploy).
        new(["vercel.json"], (name, f) => VercelFiles.Read(name, f["vercel.json"])),
    ];

    /// <summary>Every file the readers take, at the repo's root (Netlify's _redirects and _headers where its deploys find them).</summary>
    private static readonly string[] Wanted = ["render.yaml", "fly.toml", "Procfile", "app.json", "heroku.yml", "netlify.toml", "vercel.json"];

    /// <summary>What's said when the repo has none of the files.</summary>
    internal static string NothingHere(string branch) =>
        $"There are no host files at the repo's root on {branch} (render.yaml, fly.toml, Procfile, app.json, netlify.toml or vercel.json), so nothing says how another host ran it. " +
        "Use New app › Git repository: Gitberth finds how to build and run it there.";

    /// <summary>The repo's branches, its default (or the one a pasted link names) first: the branch to read is picked from them.</summary>
    public async Task<IReadOnlyList<HostTeam>> TeamsAsync(HostAccess access, CancellationToken ct = default)
    {
        var repo = await ParseAsync(access, ct);
        var remote = await RemoteAsync(repo, ct);
        var first = Preferred(repo, remote);
        return remote.Branches.Select(b => b.Name).OrderBy(n => n == first ? 0 : 1)
            .Select(n => new HostTeam(n, n == remote.DefaultBranch ? $"{n} (default)" : n)).ToList();
    }

    /// <summary>The repo itself, on the branch picked: one project.</summary>
    public async Task<IReadOnlyList<RemoteProject>> ProjectsAsync(HostAccess access, CancellationToken ct = default)
    {
        var repo = await ParseAsync(access, ct);
        var branch = access.Team ?? Preferred(repo, await RemoteAsync(repo, ct));
        return [new RemoteProject(branch, repo.Name, WebUrl(repo, await InstanceAsync(ct)), $"Branch {branch}")];
    }

    /// <summary>The branch (<paramref name="projectId"/>) cloned and its host files read; a refusal when it has none.</summary>
    public async Task<MoveProject> ReadAsync(HostAccess access, string projectId, CancellationToken ct = default)
    {
        var repo = await ParseAsync(access, ct);
        var url = WebUrl(repo, await InstanceAsync(ct));
        var dir = Path.Combine(options.WorkDir, "movein-" + Guid.NewGuid().ToString("N"));
        try
        {
            try
            {
                await git.CloneAsync(repo, projectId, dir, null, ct);
            }
            catch (GitException ex)
            {
                throw new HostRefusedException(ex.Message, tokenProblem: true);
            }
            return Project(url, projectId, repo.Name, Files(dir));
        }
        finally
        {
            DeployPaths.TryDeleteDirectory(dir);
        }
    }

    /// <summary>
    /// The host files a clone has (by name), for <see cref="Project"/>: those at its root, and Netlify's _redirects and
    /// _headers where its deploys find them (for the review's notes on rules that can't come over).
    /// </summary>
    internal static Dictionary<string, string> Files(string root)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Wanted)
            if (RepoFiles.ReadInside(root, Path.Combine(root, name), MaxBytes) is { } text) files[name] = text;
        if (files.ContainsKey("netlify.toml"))
        {
            var dir = NetlifyConfig.BaseFolder(root) ?? "";
            var (redirects, headers) = HostRouting.RedirectsAndHeaders(root, dir);
            if (redirects is not null) files["_redirects"] = redirects;
            if (headers is not null) files["_headers"] = headers;
        }
        return files;
    }

    /// <summary>
    /// The project a repo's host files describe (<paramref name="files"/>: their text by name), each service's code the repo
    /// at <paramref name="url"/> on <paramref name="branch"/>, in the folder its file names. A refusal that sends the owner
    /// back to the URL when the repo has none of the files, or they describe no app.
    /// </summary>
    internal static MoveProject Project(string url, string branch, string name, IReadOnlyDictionary<string, string> files)
    {
        var project = new MoveProject { Host = HostKind.Repo, Id = branch, Name = name };
        var read = new List<string>();
        var folders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reader in Readers)
        {
            var present = reader.Names.Where(files.ContainsKey).ToList();
            if (present.Count == 0) continue;
            var label = Words(present);
            read.AddRange(present);
            // A key another file's app has already: this file's app is read under a name of its own (an app's name is its key).
            var found = reader.Read(Free(name, project), files);
            var added = new List<MoveService>();
            foreach (var service in found.Services)
            {
                var folder = service.Code.Image is null ? (service.Code.Folder ?? "").Trim('/') : null;
                if (folder is not null && folders.TryGetValue(folder, out var first))
                {
                    project.Notes.Add(new(NoteKind.Info, $"{label} describes an app in {Where(folder)} too: the one {The(first)} describes there comes over."));
                    continue;
                }
                if (project.Services.Any(s => s.Key == service.Key))
                {
                    project.Notes.Add(new(NoteKind.Info, $"{label} describes {service.Name}, which another file's app has the name of: it's left out. Make it with New app if it's another app."));
                    continue;
                }
                service.Code = service.Code.Image is not null ? service.Code
                    : reader.OwnRepos && service.Code.RepoUrl is { } own && !SameRepo(own, url) ? service.Code
                    : new MoveCode(url, reader.OwnRepos && service.Code.Branch is { Length: > 0 } fileBranch ? fileBranch : branch, service.Code.Folder);
                // Two files' apps with the same name: the later one is named for its folder.
                if (project.Services.Any(s => s.Name == service.Name))
                    service.Name = Unique($"{service.Name}-{(folder is { Length: > 0 } f ? f.Split('/')[^1] : "app")}", project);
                added.Add(service);
            }
            foreach (var service in added)
                if (service.Code.Image is null) folders.TryAdd((service.Code.Folder ?? "").Trim('/'), label);
            if (added.Count == 0 && found.Services.Count > 0) continue;
            var keys = added.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            project.Services.AddRange(added);
            foreach (var store in found.Datastores)
            {
                store.UsedBy.RemoveAll(u => !keys.Contains(u.ServiceKey));
                project.Datastores.Add(store);
            }
            project.Shared.AddRange(found.Shared);
            project.Notes.AddRange(found.Notes);
        }
        if (read.Count == 0) throw new HostRefusedException(NothingHere(branch), tokenProblem: true);
        if (project.Services.Count == 0)
            throw new HostRefusedException(
                $"Gitberth read the repo's {Words(read)} on {branch}, but found no app in {(read.Count == 1 ? "it" : "them")} that it can make. Use New app › Git repository to make one from the repo.",
                tokenProblem: true);
        project.Notes.Insert(0, new(NoteKind.Info, $"Read from the repo's {Words(read)} on {branch}. Each app is built from this repo and branch, in the folder its file names."));
        // A repo's file can name any domain, and adding one that has no DNS record yet makes one pointing here: none comes in
        // ticked, so the owner picks the ones that are theirs.
        foreach (var service in project.Services.Where(s => s.Domains.Count > 0))
        {
            foreach (var domain in service.Domains) domain.Include = false;
            service.Notes.Add(new(NoteKind.Info,
                "Its domains come from the repo's files, so they start unticked: tick the ones that are yours. A name with no DNS record yet gets one pointing here when it's added."));
        }
        return project;
    }

    // ---- the repo ----

    private async Task<string> InstanceAsync(CancellationToken ct) => gitLab is null ? GitLabRepoRef.DefaultInstance : await gitLab.InstanceAsync(ct);

    // The URL pasted, read as New app reads it; a refusal (the URL's own problem) sends the owner back to it.
    private async Task<RepoRef> ParseAsync(HostAccess access, CancellationToken ct)
    {
        var hosts = gitHosts is null ? [] : await gitHosts.ListAsync(ct);
        if (!RepoUrls.TryParse(access.Token, await InstanceAsync(ct), hosts, out var repo, out var error) || repo is null)
            throw new HostRefusedException(error ?? RepoUrls.Empty, tokenProblem: true);
        return repo;
    }

    private async Task<RemoteInfo> RemoteAsync(RepoRef repo, CancellationToken ct)
    {
        RemoteInfo remote;
        try
        {
            remote = await git.LsRemoteAsync(repo, ct);
        }
        catch (GitException ex)
        {
            throw new HostRefusedException(ex.Message, tokenProblem: true);
        }
        if (remote.Branches.Count == 0) throw new HostRefusedException("This repository has no branches yet. Push a commit first.", tokenProblem: true);
        return remote;
    }

    // The branch a pasted link names (…/tree/dev), else the repo's default, else its first.
    private static string Preferred(RepoRef repo, RemoteInfo remote) =>
        (repo.TreeOf is { } tree ? GitHubRepoRef.ResolveTreePath(tree, remote.Branches.Select(b => b.Name))?.Branch : null)
        ?? remote.DefaultBranch ?? remote.Branches[0].Name;

    /// <summary>The repo's own address, without a link's branch or folder: what each app's code is (New app reads it the same way).</summary>
    internal static string WebUrl(RepoRef repo, string gitLabInstance) =>
        GitHostWords.WebUrl(repo.AppOwner, repo.AppRepo, gitLabInstance) ?? (repo as PlainGitRepoRef)?.Url ?? repo.FullName;

    private static bool SameRepo(string other, string url) =>
        string.Equals(Plain(other), Plain(url), StringComparison.OrdinalIgnoreCase);

    // An address without its scheme, www., .git or last slash, for comparing.
    private static string Plain(string url)
    {
        var u = url.Trim().TrimEnd('/');
        if (u.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) u = u[..^4];
        var scheme = u.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) u = u[(scheme + 3)..];
        return u.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u[4..] : u;
    }

    // ---- names ----

    // The repo's name, or with -2, -3… when an app of the project has it as its key already.
    private static string Free(string name, MoveProject project)
    {
        var candidate = name;
        for (var n = 2; project.Services.Any(s => s.Key == candidate); n++) candidate = $"{name}-{n}";
        return candidate;
    }

    private static string Unique(string name, MoveProject project)
    {
        var candidate = name;
        for (var n = 2; project.Services.Any(s => s.Name == candidate); n++) candidate = $"{name}-{n}";
        return candidate;
    }

    private static string Where(string folder) => folder.Length == 0 ? "the repo's root" : $"{folder}/";

    // "the Procfile", "render.yaml": a file's name as a sentence has it.
    private static string The(string files) => files.StartsWith("Procfile", StringComparison.Ordinal) ? "the " + files : files;

    private static string Words(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];
}
