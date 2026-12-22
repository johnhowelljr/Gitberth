using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Components.NewApp;
using Gitberth.Components.Shared.Network;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Previews;
using Gitberth.Services;
using Gitberth.Sources;
using Gitberth.Templates;
using Gitberth.Uptime;
using ModelContextProtocol.Server;

namespace Gitberth.Agents.Tools;

/// <summary>A variable for set_env_vars and create_app.</summary>
public sealed record EnvVarInput(
    [property: Description("The variable's name, like DATABASE_URL.")] string Name,
    [property: Description("Its value. A secret's value is written and never read back.")] string Value,
    [property: Description("Mask it everywhere and keep it out of logs. A password-like name or value is secret anyway. A Git app's RAILPACK_ variable " +
        "can't be secret (Railpack writes it into its plan and the image): name the secret as $NAME in it, from a variable of its own.")] bool? Secret = null,
    [property: Description("Git apps: which deploys get it: all (default), production, preview, or one of the app's environments by its name (staging).")] string? Scope = null,
    [property: Description("Git apps: pass it to the build too.")] bool? BuildTime = null);

/// <summary>A port for update_app_settings: the whole list replaces the app's ports.</summary>
public sealed record PortInput(
    [property: Description("The port inside the container.")] int ContainerPort,
    [property: Description("lan (every device on the network, the default), host_only (127.0.0.1 on the host) or internal (other containers only).")] string? Access = null,
    [property: Description("The port on the host; leave out for a free one (lan and host_only).")] int? HostPort = null,
    [property: Description("tcp (default) or udp.")] string? Protocol = null,
    [property: Description("The web port: the one Open, domains and the health check use. At most one, TCP.")] bool? Web = null);

/// <summary>
/// Creating, changing and deleting apps, as New app and an app's Settings, Environment and Network tabs do: each through
/// the same service, with the same checks. Admin access.
/// </summary>
[McpServerToolType]
public sealed class AppAdminTools(AgentContext ctx, AppCatalog catalog, AppService apps, AppActions actions, AppSettingsService settings,
    Lazy<AppCreator> creator, ComposeApps compose, GitClient git, ProjectAnalyzer analyzer, RepoVariables repoVariables, PreviewService previews,
    DatabaseService databases, DeployHooks hooks, UptimeSettings uptimeSettings, DomainService domains, GitberthOptions options,
    TemplateCatalog templates, TemplateInstaller installer, Images.ImageService images, GitLabApi? gitLab = null, Railpack.IRailpackPlanner? railpack = null,
    Git.GitHostStore? gitHosts = null, ServerMove? move = null, EnvironmentActions? environments = null)
{
    [McpServerTool(Name = "move_app", Title = "Move an app between this host and servers", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Moves an app, its data included, as its Settings' Move does: from this host onto a Proxmox server in Settings › Engines, or from its server " +
        "back to this host (server: \"this host\") or onto another server. It's down while its data is copied: on this host it's stopped and its volumes' files, " +
        "its Postgres database and its Redis are read; on a server it's stopped first, and they're read through its agents while its app doesn't run (its container held). It's made " +
        "where it goes with its data in place (on this host: its volumes, a database of its own on this host's Postgres server for new databases, a Redis " +
        "container of its own), and only once it passes its checks is it switched there and what it had where it was removed. On a server it gets its own " +
        "address on the LAN (moved between servers, its network card stays its own, so DHCP may give it the same one); on this host, this host's address and a port of it. " +
        "Its domains follow it; its previews are removed and come back at their next commit. If anything fails before the switch, it stays where it was, " +
        "started again as it was. Pass confirm with the app's name. Returns at once with the deployment_id of the move's run; with wait it follows it (up to 10 minutes).")]
    public async Task<object> MoveApp(
        [Description("The app: its key, name or number.")] string app,
        [Description("The app's name, repeated, to show the move is meant.")] string? confirm = null,
        [Description("Where it goes: a server's ID or name in Settings › Engines, or \"this host\". Leave out when there's only one place it can go.")] string? server = null,
        [Description("Wait for the move to end (up to 10 minutes) and return how it went.")] bool wait = false,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        AgentContext.Confirm(confirm, view.Summary, "move");
        if (move is null) throw ToolError.Conflict("This Gitberth can't move apps to a server.");
        if (view.Row is not { } row) throw ToolError.Conflict($"{view.Summary.Title} isn't one of Gitberth's apps, so it isn't moved.");
        var home = server is not null && (string.Equals(server.Trim(), ServerMove.ThisHost, StringComparison.OrdinalIgnoreCase)
            || string.Equals(server.Trim(), Gitberth.Engines.HomeEngine.HomeId, StringComparison.OrdinalIgnoreCase));
        var to = server is null || home ? null : move.Servers().FirstOrDefault(s => string.Equals(s.Id, server.Trim(), StringComparison.Ordinal)
            || string.Equals(s.Name, server.Trim(), StringComparison.OrdinalIgnoreCase));
        if (server is not null && !home && to is null) throw ToolError.NotFound($"There's no server {server} in Settings › Engines that runs Gitberth's apps.");
        var plan = await move.PlanAsync(row.Id, home ? Gitberth.Engines.HomeEngine.HomeId : to?.Id, ct);
        if (plan.Refused.Count > 0) throw ToolError.Conflict(string.Join(" ", plan.Refused));
        if (plan.ServerId is not { } engineId) throw new ToolError($"Say where to move it: {string.Join(", ", plan.Servers.Select(s => s.Name))}.");
        int id;
        try
        {
            id = await move.StartAsync(row.Id, engineId, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw ToolError.Conflict(ex.Message);
        }
        if (wait)
        {
            // Its run passes its checks there, then switches it and removes what it had here: followed to the end.
            await ctx.WaitForDeployAsync(id, ct);
            while (move.IsMoving(row.Id)) await Task.Delay(250, ct);
            return await ctx.WaitForDeployAsync(id, ct);
        }
        return new
        {
            deployment_id = id,
            server = plan.Server,
            happens = plan.Happens,
            message = $"Moving {view.Summary.Title} from {plan.From} to {plan.Server}. get_deployment follows it, or call again with wait.",
            page = $"{await ctx.RootAsync(ct)}apps/{row.Id}/deployments/{id}",
        };
    }

    [McpServerTool(Name = "create_app", Title = "Create an app", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Creates an app as New app does, checked the same way, and deploys or starts it. Sources: " +
        "git (any repository URL: a GitHub repo, a project on Gitberth's GitLab (Settings › GitLab: gitlab.com unless another is set), groups and " +
        "subgroups too, a repo on a Forgejo or Gitea instance or on Bitbucket (Settings › Git hosts, list_git_hosts), or any other Git server over " +
        "https or ssh, cloned with that host's credentials in Settings › Git hosts if there are any; " +
        "built with what Gitberth detects (Railpack builds a project Gitberth doesn't know), or with its Compose file when it has one: give repo, " +
        "and maybe branch, subdirectory and build); " +
        "image (a registry's image like nginx:1.27 or ghcr.io/owner/app:latest: give image); " +
        "compose (a whole Compose file deployed as one app: give compose_yaml, and maybe web_service); " +
        "template (one of Gitberth's app templates, as list_templates lists them: give template, its inputs, and maybe a domain; its databases and secrets " +
        "are made as its page in New app makes them, and a template that needs Postgres needs a Postgres server first: create_postgres_server). " +
        "Returns the app's key, and the deployment_id of a Git, Compose or template app's first deploy (wait follows it).")]
    public async Task<object> CreateApp(
        [Description("git, image, compose or template.")] string source,
        [Description("The app's name; leave out to take the repo's, the image's or the Compose file's.")] string? name = null,
        [Description("git: the repository's URL, like https://github.com/owner/repo, https://gitlab.com/group/subgroup/project, https://bitbucket.org/workspace/repo, " +
            "https://git.example.com/owner/repo or git@git.example.com:team/web.git (a link to a branch or folder works too).")] string? repo = null,
        [Description("git: the branch to deploy; the repo's default when left out.")] string? branch = null,
        [Description("git: the folder the app is in, when it isn't the repo's root.")] string? subdirectory = null,
        [Description("git: true to deploy with the repo's Compose file, false to build one container; leave out to choose as New app does.")] bool? use_compose = null,
        [Description("git: auto (the default: what Gitberth detects, and Railpack, Railway's builder, for a project Gitberth doesn't know; Railpack when " +
            "the repo has a railpack.json and no Dockerfile) or railpack (always Railpack).")] string? build = null,
        [Description("image: the image reference, like nginx:1.27.")] string? image = null,
        [Description("compose: the whole Compose file (YAML).")] string? compose_yaml = null,
        [Description("git with Compose, or compose: the service that's the app's web service (domains, LAN port, health check); leave out to pick as New app does.")] string? web_service = null,
        [Description("Variables to set (Git and Compose apps: the Compose file's variables too).")] IReadOnlyList<EnvVarInput>? env = null,
        [Description("template: the template's id, as list_templates gives it (like uptime-kuma).")] string? template = null,
        [Description("template: its inputs by name, as list_templates lists them, like {\"ADMIN_USER\": \"admin\"}. An input left out takes its default.")]
        IReadOnlyDictionary<string, JsonElement>? inputs = null,
        [Description("template: a domain for it, like wiki.example.com, when domains are on (Settings › Domains). Its address variables (APP_URL) follow " +
            "its main domain, else its LAN address. A template whose first visitor sets it up (open_until_setup in list_templates) takes a domain only " +
            "behind Cloudflare Access (Settings › Protection), until a person turns that off.")] string? domain = null,
        [Description("Wait for the first deploy or start to end (up to 10 minutes).")] bool wait = false,
        CancellationToken ct = default)
    {
        // Each source is New app's, through the same services and checks.
        var kind = source?.Trim().ToLowerInvariant();
        if (kind != "template" && (template is not null || inputs is not null || domain is not null))
            throw new ToolError("template, inputs and domain go with source template. Any other app gets a domain once it's made, with add_domain.");
        var fromGit = kind is "git" or "github" or "gitlab" or "repo" or "forgejo" or "gitea" or "bitbucket";
        if (!fromGit && build is not null) throw new ToolError("build goes with source git: it's how a repo's image is built.");
        var alwaysRailpack = build?.Trim().ToLowerInvariant() switch
        {
            null or "" or "auto" => false,
            "railpack" => true,
            _ => throw new ToolError("build is auto or railpack."),
        };
        return kind switch
        {
            "git" or "github" or "gitlab" or "repo" => await CreateFromGitAsync(name, repo, branch, subdirectory, use_compose, alwaysRailpack, web_service, env, wait, ct),
            "image" or "registry" => await CreateFromImageAsync(name, image, env, wait, ct),
            "compose" => await CreateFromComposeAsync(name, compose_yaml, web_service, env, wait, ct),
            "template" => await CreateFromTemplateAsync(name, template, inputs, domain, env, wait, ct),
            _ => throw new ToolError("source is git, image, compose or template."),
        };
    }

    [McpServerTool(Name = "delete_app", Title = "Delete an app", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Deletes an app as its page's Delete does: its container goes, its domains come out of the tunnel, and (when asked) its images, volumes and databases' data. " +
        "A preview goes with everything of its own. Pass confirm with the app's name. This can't be undone.")]
    public async Task<object> DeleteApp(
        [Description("The app: its key, name or number.")] string app,
        [Description("The app's name, repeated, to show the delete is meant.")] string? confirm = null,
        [Description("Also delete its images.")] bool remove_images = false,
        [Description("Also delete its volumes (their data is gone for good).")] bool remove_volumes = false,
        [Description("Also delete its databases' data (Settings › Databases). A preview's always go.")] bool remove_databases = false,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var s = view.Summary;
        AgentContext.Confirm(confirm, s, "delete");
        if (AppCommands.Refusal(s, ContainerAction.Remove) is { } refusal) throw ToolError.Conflict(refusal);
        if (view.Row is { IsPreview: true } preview)
        {
            await previews.RemoveAsync(preview.Id, ct);
            return new { deleted = s.Title, message = $"Removed the preview {s.Title}: a new commit on its branch or pull request makes it again." };
        }
        if (view.Row is { Deployed: true } row)
        {
            // An app on a server keeps its data in its containers' volumes there, which go with them: asked for, or refused.
            if (!remove_volumes && await actions.KeepsDataOnServerAsync(row, ct) is { } kept)
                throw ToolError.Conflict($"{kept} Pass remove_volumes: true to delete it with them, or keep it.");
            var report = await actions.DeleteAsync(row.Id, remove_images, remove_volumes, remove_databases);
            var trouble = report.Notes.Where(n => n.Problem).Select(n => n.Text).ToList();
            return new
            {
                deleted = s.Title,
                message = trouble.Count > 0 ? $"Deleted {s.Title}. Its domains couldn't all be taken out of the tunnel yet: Gitberth tries again." : $"Deleted {s.Title}.",
                notes = trouble.Count > 0 ? trouble : null,
            };
        }
        var result = await actions.RemoveAsync(s.Key, new RemoveOptions(remove_volumes, remove_images, remove_databases), ct);
        if (!result.Ok) throw ToolError.Conflict(result.Message);
        return new { deleted = s.Title, message = result.Message };
    }

    [McpServerTool(Name = "set_env_vars", Title = "Set environment variables", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Sets and removes an app's environment variables, as its Environment tab does, and applies them: a Git app is redeployed without a build " +
        "(or rebuilt when a build-time variable changed), any other app's container is recreated with them. Secret values are written and never returned. " +
        "Variables Gitberth sets from the app's databases aren't changed here.")]
    public async Task<object> SetEnvVars(
        [Description("The app: its key, name or number.")] string app,
        [Description("Variables to add or change.")] IReadOnlyList<EnvVarInput>? set = null,
        [Description("Names of variables to remove (every scope of the name, unless remove_scope says one).")] IReadOnlyList<string>? remove = null,
        [Description("Git apps: only remove the names' values for this scope: all, production, preview, or an environment's name (staging).")] string? remove_scope = null,
        [Description("Git apps: save them for the next deploy instead of deploying now.")] bool next_deploy = false,
        [Description("Wait for the change (or its deploy) to end, up to 10 minutes.")] bool wait = false,
        CancellationToken ct = default)
    {
        if ((set?.Count ?? 0) == 0 && (remove?.Count ?? 0) == 0) throw new ToolError("Give variables to set, or names to remove.");
        var view = await ctx.AppAsync(app, ct);
        var loaded = await LoadAsync(view, ct);
        if (loaded.Access.ReadOnly.Contains(SettingField.Env)) throw ToolError.Conflict(loaded.Access.Recreate ?? $"Gitberth doesn't change {view.Summary.Title}'s environment.");
        // [builder B, B6] An uploaded app is built as a Git app is: its variables may go to the build too.
        var isGit = view.Summary.Source is AppSource.Git or AppSource.Upload;
        var managed = view.Summary.AppId is int appId ? (await databases.RowsAsync(appId, ct)).Select(d => d.Variable).ToHashSet(StringComparer.Ordinal) : [];
        var draft = ContainerSettingsDraft.From(loaded.Container, loaded.Options.SecretKeys);
        // The app's environments, which a variable's scope may name.
        IReadOnlyList<string> names = isGit && view.Row is { IsPreview: false } own ? await previews.EnvironmentNamesAsync(own.Id, ct) : [];
        foreach (var v in set ?? [])
        {
            var key = v.Name?.Trim() ?? "";
            if (key.Length == 0) throw new ToolError("A variable needs a name.");
            if (!isGit && managed.Contains(key)) throw ToolError.Conflict($"Gitberth sets {key} from {view.Summary.Title}'s database: remove the database to change it.");
            var (scope, environment) = Scope(v.Scope, isGit, names);
            if (draft.Env.FirstOrDefault(r => !r.Removed && r.Key == key && r.Scope == scope && r.Environment == environment) is { } row)
            {
                row.Value = v.Value ?? "";
                row.FromImage = false;
            }
            else
            {
                row = draft.AddEnv(key, v.Value ?? "");
                row.Scope = scope;
                row.Environment = environment;
            }
            if (v.Secret is bool secret) row.Secret = secret;
            if (v.BuildTime is bool build)
            {
                if (!isGit && build) throw new ToolError($"Only Git apps have a build: {key} can't be build-time on {view.Summary.Title}.");
                row.BuildTime = build;
            }
        }
        (EnvScope Scope, string Environment)? removeScope = remove_scope is null ? null : Scope(remove_scope, isGit, names);
        foreach (var name in remove ?? [])
        {
            var key = name.Trim();
            if (!isGit && managed.Contains(key)) throw ToolError.Conflict($"Gitberth sets {key} from {view.Summary.Title}'s database: remove the database instead.");
            var rows = draft.Env.Where(r => !r.Removed && r.Key == key && (removeScope is null || r.Scope == removeScope.Value.Scope && r.Environment == removeScope.Value.Environment)).ToList();
            if (rows.Count == 0) throw ToolError.NotFound($"{view.Summary.Title} has no variable {key}{(removeScope is { } sc ? $" for {EnvScopes.Label(sc.Scope, sc.Environment)}" : "")}.");
            foreach (var r in rows) draft.RemoveEnv(r);
        }
        if (draft.Problems() is { Count: > 0 } problems) throw new ToolError(string.Join(" ", problems));
        var optionsDraft = AppOptionsDraft.From(loaded.Options);
        var edit = new SettingsEdit(loaded.ContainerId, loaded.Container, draft.ToSettings(), loaded.Options,
            optionsDraft.ToOptions() with { SecretKeys = draft.SecretKeys(loaded.Options.SecretKeys) }, loaded.Git, loaded.Git);
        return await ApplyEditAsync(view, edit, next_deploy ? ApplyTiming.NextDeploy : ApplyTiming.Now, wait, ct);
    }

    // Open world: its image may be pulled from any registry, as create_app's is.
    [McpServerTool(Name = "update_app_settings", Title = "Change an app's settings", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Changes an app's settings, as its Settings and Network tabs do, and applies them the way the page would (live where Docker can, else a redeploy or a recreate): " +
        "name, health check path, memory and CPU limits, restart policy, an image app's image and tag (pulled first when it isn't on this host) and updates policy, " +
        "a Git app's auto-deploy, build filters, ignored build step, base image updates and whether a new commit waits for its checks (your CI) before going live, " +
        "the down page and its message, the uptime check, " +
        "whether its domains go through Gitberth's edge and whether the edge counts its visits, " +
        "or the whole list of ports (on its own: not with other container settings in the same call). Only what's given changes. " +
        "Previews: set_previews and set_preview_settings.")]
    public async Task<object> UpdateAppSettings(
        [Description("The app: its key, name or number.")] string app,
        [Description("The app's name as Gitberth shows it.")] string? name = null,
        [Description("The path the health check asks for, like /health; empty for none.")] string? health_path = null,
        [Description("Memory limit in MiB; 0 for none.")] int? memory_mb = null,
        [Description("CPU limit in cores, like 0.5 or 2; 0 for none.")] double? cpus = null,
        [Description("no, always, unless-stopped or on-failure.")] string? restart_policy = null,
        [Description("With on-failure only: how many times Docker restarts it before giving up (0: no limit).")] int? restart_retries = null,
        [Description("Image apps: the image and tag or digest to run, like nginx:1.31 (list_image_tags lists them). Pulled first when it isn't on this host, " +
            "with the app's registry sign-in; then the app is recreated on it.")] string? image = null,
        [Description("Image apps: off (when I ask), notify (tell me) or auto (update by itself).")] string? updates = null,
        [Description("Git apps: deploy new commits by themselves.")] bool? auto_deploy = null,
        [Description("Git apps: build filters, one pattern per line as in a .gitignore (a !pattern line gives back what an earlier one took): a commit deploys by itself only when it changes a file these match. Empty for any file.")] string? watch_paths = null,
        [Description("Git apps: a commit whose changed files all match these patterns doesn't deploy by itself; a !pattern line gives back what an earlier one took. Empty for none.")] string? ignored_paths = null,
        [Description("Git apps: the ignored build step, as Vercel's: one command run before a new commit deploys by itself, in the app's folder (git, bash, curl and Node, the commit's last 10 commits, Vercel's variables); exit 0 skips the commit, any other exit builds it. A vercel.json ignoreCommand wins. Empty for none.")] string? ignored_build_step = null,
        [Description("Git apps: auto (what Gitberth detects, else Railpack) or railpack (always Railpack). A custom Dockerfile is written in the app's Settings tab.")]
        string? build = null,
        [Description("Git and uploaded apps: what a new build of a base image their image was built from (a FROM line's tag) does: rebuild (the commit it runs, built again with it in the automatic updates' hours), notify (tell me: its page, the dashboard and a notification) or off.")] string? base_image_updates = null,
        [Description("Git apps: wait for checks before going live: off, all (every check the commit has on its Git host must pass) or named (the checks in check_names). " +
            "A new commit that deploys by itself is built, then waits: all passed, it goes live; one failed or was cancelled, or not done in time, it ends Failed and the running " +
            "version stays. Gitberth's own status never counts. Not on a plain Git server.")] string? wait_for_checks = null,
        [Description("Git apps, with wait_for_checks named: the checks to wait for, one per line, as the Git host names them (a GitHub workflow job's name, like build; a commit status's context; a GitLab job's name).")] string? check_names = null,
        [Description("Git apps: whether previews wait for their commit's checks too (off by default).")] bool? checks_for_previews = null,
        [Description("Git apps: the minutes a deploy waits for its checks before it gives up and ends Failed (1 to 720; 60 by default).")] int? checks_minutes = null,
        [Description("Git and uploaded apps: rolling releases: off, automatic (each stage gives the new version its share of visitors for its minutes, " +
            "then everyone) or by_hand (each stage waits for advance_rollout). Production only; the new version must be able to run next to the old one " +
            "(no volume, a domain through Gitberth's edge). A rollback, a restart or a settings change goes live at once.")] string? rolling_releases = null,
        [Description("With rolling_releases: the stages as percent:minutes, comma between, up to 4, shares rising (like 10:5, 50:10; after the last, everyone). " +
            "10:5 by default.")] string? rollout_stages = null,
        [Description("With rolling_releases: roll back by itself when the new version's share of server errors (5xx) goes well above the running one's " +
            "(on by default).")] bool? rollout_auto_rollback = null,
        [Description("Show the down page on the app's domains while it can't be served.")] bool? down_page = null,
        [Description("The down page's message; empty for none.")] string? down_page_message = null,
        [Description("Check the app from outside (its main domain, else its LAN address).")] bool? uptime_check = null,
        [Description("The path the uptime check asks for; empty for /.")] string? uptime_path = null,
        [Description("Its domains go through Gitberth's edge, which counts their traffic (on by default). Off sends them straight to the app, for one " +
            "that needs gRPC or HTTP/2 to it; then nothing is counted. Turning it on again also tries the edge again after a check held it back.")] bool? through_edge = null,
        [Description("Gitberth's edge counts the app's visits (on by default); off, nothing is recorded for it.")] bool? analytics = null,
        [Description("The app's ports, as a whole new list.")] IReadOnlyList<PortInput>? ports = null,
        [Description("Git apps: save container changes for the next deploy instead of deploying now.")] bool next_deploy = false,
        [Description("Wait for the change (or its deploy) to end, up to 10 minutes.")] bool wait = false,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var title = view.Summary.Title;
        var done = new List<object>();
        var containerChange = name is not null || health_path is not null || memory_mb is not null || cpus is not null || restart_policy is not null
            || restart_retries is not null || updates is not null || auto_deploy is not null || watch_paths is not null || ignored_paths is not null
            || ignored_build_step is not null || build is not null || image is not null || base_image_updates is not null
            || wait_for_checks is not null || check_names is not null || checks_for_previews is not null || checks_minutes is not null
            || rolling_releases is not null || rollout_stages is not null || rollout_auto_rollback is not null;
        if (ports is not null && containerChange) throw new ToolError("Change the ports in a call of their own: both may recreate the app.");
        if (!containerChange && ports is null && down_page is null && down_page_message is null && uptime_check is null && uptime_path is null
            && through_edge is null && analytics is null)
            throw new ToolError("Say what to change: get_app shows the settings as they are.");
        // The Settings tab has no Image field for a Git or Compose app: their images come from their repo or Compose file.
        if (image is not null && view.Summary.Source == AppSource.Git)
            throw new ToolError($"{title} is a Git app: its image is built from its repo, so image is an image app's.");
        // [builder B, B6]
        if (image is not null && view.Summary.Source == AppSource.Upload)
            throw new ToolError($"{title} is an uploaded app: its image is built from its upload, so image is an image app's.");
        if (image is not null && view.Row?.IsCompose == true)
            throw new ToolError($"{title} is a Compose app: its images are its Compose file's, so image is an image app's.");
        if (containerChange)
        {
            var loaded = await LoadAsync(view, ct);
            var draft = ContainerSettingsDraft.From(loaded.Container, loaded.Options.SecretKeys);
            if (image is not null) draft.Image = await ImageToRunAsync(view, loaded, image, ct);
            var optionsDraft = AppOptionsDraft.From(loaded.Options);
            if (name is not null) optionsDraft.Name = name;
            if (health_path is not null) optionsDraft.HealthCheckPath = health_path;
            if (updates is not null) optionsDraft.Updates = UpdatesOf(updates);
            if (optionsDraft.NameProblem is { } nameProblem) throw new ToolError(nameProblem);
            var gitDraft = loaded.Git is { } g ? GitOptionsDraft.From(g) : null;
            if ((auto_deploy is not null || watch_paths is not null || ignored_paths is not null || ignored_build_step is not null) && gitDraft is null)
                throw new ToolError($"{title} isn't deployed from a repo: auto_deploy, build filters and the ignored build step are a Git app's.");
            if (build is not null && gitDraft is null) throw new ToolError($"{title} isn't deployed from a repo: build is a Git app's.");
            if (base_image_updates is not null && (gitDraft is null || view.Row?.IsPreview == true))
                throw new ToolError(gitDraft is null ? $"Gitberth doesn't build {title}, so it has no base images: base_image_updates is a Git or uploaded app's."
                    : $"{title} is a preview: it follows its app's base image updates.");
            var checksAsked = wait_for_checks is not null || check_names is not null || checks_for_previews is not null || checks_minutes is not null;
            if (checksAsked && (gitDraft is null || view.Row is not { FromRepo: true } || view.Row.IsPreview))
                throw new ToolError(view.Row?.IsPreview == true ? $"{title} is a preview: it waits for checks as its app's settings say."
                    : $"{title} isn't deployed from a repo, so it has no commit checks to wait for: wait_for_checks is a Git app's.");
            var rollingAsked = rolling_releases is not null || rollout_stages is not null || rollout_auto_rollback is not null;
            if (rollingAsked && (gitDraft is null || view.Row?.IsPreview == true || view.Row?.IsCompose == true))
                throw new ToolError(view.Row?.IsPreview == true ? $"{title} is a preview: it goes live at once; rolling releases are production's."
                    : view.Row?.IsCompose == true ? $"{title} is a Compose app, whose services docker compose replaces in place: it can't roll out."
                    : $"Gitberth doesn't build {title}: rolling_releases is a Git or uploaded app's.");
            if (gitDraft is not null)
            {
                if (auto_deploy is bool on) gitDraft.AutoDeploy = on;
                if (watch_paths is not null) gitDraft.WatchPaths = watch_paths;
                if (ignored_paths is not null) gitDraft.IgnoredPaths = ignored_paths;
                if (ignored_build_step is not null) gitDraft.IgnoreCommand = ignored_build_step;
                // A custom Dockerfile's text stays with the app, for when its Build is set back to it in the Settings tab.
                if (build is not null) gitDraft.DockerfileMode = BuildOf(build);
                if (base_image_updates is not null) gitDraft.BaseImages = BaseImagesOf(base_image_updates);
                if (wait_for_checks is not null) gitDraft.ChecksMode = ChecksModeOf(wait_for_checks);
                if (check_names is not null) gitDraft.CheckNames = check_names;
                if (checks_for_previews is bool previewsWait) gitDraft.ChecksPreviews = previewsWait;
                if (checks_minutes is int minutes) gitDraft.ChecksMinutes = minutes;
                if (rolling_releases is not null) (gitDraft.RollingOn, gitDraft.RolloutManual) = RollingOf(rolling_releases);
                if (rollout_stages is not null) gitDraft.RolloutStages = rollout_stages;
                if (rollout_auto_rollback is bool rollsBack) gitDraft.RolloutAutoRollback = rollsBack;
                if (rollingAsked && !gitDraft.RollingOn && rolling_releases is null)
                    throw new ToolError($"{title} has rolling releases off: say rolling_releases (automatic or by_hand) with them.");
                if (gitDraft.RollingProblem is { } rollingProblem) throw new ToolError(rollingProblem);
                if (checksAsked && gitDraft.ChecksMode == ChecksMode.Off && wait_for_checks is null)
                    throw new ToolError($"{title} doesn't wait for checks: say wait_for_checks (all or named) with them.");
                if ((gitDraft.WatchProblem ?? gitDraft.IgnoredProblem ?? gitDraft.IgnoreCommandProblem ?? gitDraft.ChecksProblem) is { } filterProblem) throw new ToolError(filterProblem);
            }
            var wanted = draft.ToSettings();
            if (memory_mb is not null || cpus is not null)
                wanted = wanted with
                {
                    Resources = wanted.Resources with
                    {
                        MemoryBytes = memory_mb is int m ? (m <= 0 ? null : (long)m * 1024 * 1024) : wanted.Resources.MemoryBytes,
                        Cpus = cpus is double c ? (c <= 0 ? null : c) : wanted.Resources.Cpus,
                    },
                };
            if (restart_policy is not null || restart_retries is not null)
            {
                var policy = restart_policy is not null ? RestartOf(restart_policy) : string.IsNullOrEmpty(wanted.Restart.Name) ? "no" : wanted.Restart.Name;
                if (restart_retries is int tries && (tries < 0 || policy != "on-failure"))
                    throw new ToolError(tries < 0 ? "restart_retries is 0 or more." : "restart_retries goes with the on-failure restart policy only.");
                // As the Settings tab has it: only on-failure counts tries, so any other policy has none.
                wanted = wanted with { Restart = new RestartSetting(policy, policy == "on-failure" ? restart_retries ?? Math.Max(0, wanted.Restart.MaximumRetryCount) : 0) };
            }
            var edit = new SettingsEdit(loaded.ContainerId, loaded.Container, wanted, loaded.Options,
                optionsDraft.ToOptions() with { SecretKeys = draft.SecretKeys(loaded.Options.SecretKeys) }, loaded.Git, gitDraft?.ToOptions() ?? loaded.Git);
            done.Add(await ApplyEditAsync(view, edit, next_deploy ? ApplyTiming.NextDeploy : ApplyTiming.Now, wait, ct));
        }
        if (ports is not null) done.Add(await SetPortsAsync(view, ports, wait, ct));
        if (down_page is not null || down_page_message is not null || uptime_check is not null || uptime_path is not null)
        {
            var id = view.Summary.AppId ?? (await catalog.AdoptAsync(view.Summary.Key, ct)).Id;
            var current = await uptimeSettings.OfAsync(id, ct) ?? throw ToolError.NotFound($"There's no app called {app}.");
            if (down_page is not null || down_page_message is not null)
            {
                var on = down_page ?? current.DownPage;
                var message = down_page_message is null ? current.Message : down_page_message.Trim().Length == 0 ? null : down_page_message;
                if (await uptimeSettings.SetDownPageAsync(id, on, message, ct) is { } error) throw ToolError.Conflict(error);
                done.Add(new { down_page = on, down_page_message = message });
            }
            if (uptime_check is not null || uptime_path is not null)
            {
                var on = uptime_check ?? current.Uptime;
                var path = uptime_path is null ? current.Path : uptime_path.Trim().Length == 0 || uptime_path.Trim() == "/" ? null : uptime_path.Trim();
                if (await uptimeSettings.SetUptimeAsync(id, on, path, ct) is { } error) throw ToolError.Conflict(error);
                done.Add(new { uptime_check = on, uptime_path = UptimeMonitor.PathOf(path) });
            }
        }
        if (through_edge is not null || analytics is not null)
        {
            var id = view.Summary.AppId ?? (await catalog.AdoptAsync(view.Summary.Key, ct)).Id;
            if (through_edge is bool edge)
            {
                var (error, _) = await domains.SetThroughEdgeAsync(id, edge, ct);
                if (error is not null) throw ToolError.Conflict(error);
                done.Add(new { through_edge = edge });
            }
            if (analytics is bool counted)
            {
                var (error, _) = await domains.SetAnalyticsAsync(id, counted, ct);
                if (error is not null) throw ToolError.Conflict(error);
                done.Add(new { analytics = counted });
            }
        }
        return new { app = title, done };
    }

    [McpServerTool(Name = "set_preview_settings", Title = "Change preview settings", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Changes a Git app's preview settings, as its Settings tab's Previews section does: how many previews run at most, the days without a new commit " +
        "before one is removed, whether pull requests from forks get previews and whether those get the app's secret variables, whether previews' domains are " +
        "behind Cloudflare Access, each preview's database (none of its own, an empty one, or a copy of production's), and whether previews and environments get " +
        "the app's extra permissions (an Owner's or Admin's to change). Only what's given changes; previews on or off is set_previews. Forks: " + ForkWarning +
        " Their secrets: " + ForkSecretsWarning + " A copy of production's database: " + CopyWarning + " Extra permissions: " + HostAccessWarning)]
    public async Task<object> SetPreviewSettings(
        [Description("The app: its key, name or number.")] string app,
        [Description("How many previews run at most (1 to 20); more wait for one to be removed.")] int? limit = null,
        [Description("Days without a new commit before a preview is removed (1 to 365).")] int? expiry_days = null,
        [Description("Whether pull requests from forks get previews: anyone's code, built and run on this server. Turning it off turns fork_secrets off too.")] bool? forks = null,
        [Description("Whether previews of pull requests from forks get the app's secret variables (its own, the shared ones and the repo's), and a copy of production's database when previews get one; off, they get its plain ones only and an empty database. Needs forks on.")] bool? fork_secrets = null,
        [Description("Whether previews' domains are behind Cloudflare Access (visitors sign in first).")] bool? @protect = null,
        [Description("Each preview's database: none (none of its own), empty (an empty one, the default) or copy_of_production.")] string? databases = null,
        [Description("Whether previews and environments of the repo's own branches get the app's extra permissions: capabilities beyond Docker's own, security options " +
            "but no-new-privileges, sysctls and GPUs (a pull request from a fork never does). Only an Owner's or Admin's token can change it.")] bool? host_access = null,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var row = view.Row is { Source: AppSource.Git, ParentAppId: null } r ? r : throw ToolError.Conflict($"{view.Summary.Title} isn't a Git app, so it has no previews.");
        if (limit is null && expiry_days is null && forks is null && fork_secrets is null && @protect is null && databases is null && host_access is null)
            throw new ToolError("Say what to change: get_app shows the previews' settings as they are.");
        if (limit is < 1 or > 20) throw new ToolError("limit is between 1 and 20.");
        if (expiry_days is < 1 or > 365) throw new ToolError("expiry_days is between 1 and 365.");
        var current = PreviewSettings.Of(row);
        var withForks = forks ?? current.Forks;
        if (fork_secrets == true && !withForks) throw new ToolError("fork_secrets needs forks on: turn forks on in the same call.");
        var next = current with
        {
            Limit = limit ?? current.Limit,
            ExpiryDays = expiry_days ?? current.ExpiryDays,
            Forks = withForks,
            // Forks off takes their secrets with them, so turning forks on again later starts without.
            ForkSecrets = withForks && (fork_secrets ?? current.ForkSecrets),
            Protect = @protect ?? current.Protect,
            Databases = databases is null ? current.Databases : DatabasesOf(databases),
            HostAccess = host_access ?? current.HostAccess,
        };
        var saved = await previews.SaveSettingsAsync(row.Id, next, ct);
        if (saved.Problem is { } problem) throw new ToolError(problem);
        // What the Previews section's banners say while these are on.
        List<string> warnings = [];
        if (next.Forks) warnings.Add(ForkWarning);
        if (next.ForkSecrets) warnings.Add(ForkSecretsWarning);
        if (next.Databases == PreviewDatabaseMode.CopyOfProduction) warnings.Add(CopyWarning);
        if (next.HostAccess && PreviewCopy.ExtraPermissions(GitExtras.Parse(row.RuntimeExtras)).Count > 0) warnings.Add(HostAccessWarning);
        if (saved.Warning is { } warning) warnings.Add(warning);
        return new
        {
            app = view.Summary.Title,
            mode = next.Mode.ToString(),
            limit = next.Limit,
            expiry_days = next.ExpiryDays,
            forks = next.Forks,
            fork_secrets = next.ForkSecrets,
            protect = next.Protect,
            databases = next.Databases.ToString(),
            host_access = next.HostAccess,
            warnings = warnings.Count > 0 ? warnings : null,
        };
    }

    /// <summary>The Previews section's banner while pull requests from forks get previews.</summary>
    internal const string ForkWarning = "Whoever opens a pull request from a fork decides what its preview builds and runs here, on your network. " +
        "Turn this on only if you trust everyone who can open one.";

    /// <summary>The Previews section's banner while forks' previews get the app's secrets.</summary>
    internal const string ForkSecretsWarning = "A fork's code can read every variable its preview gets, so whoever opens a pull request from a fork can read " +
        "the app's secrets, the shared ones that reach it, and the repo's.";

    /// <summary>The Previews section's banner while previews and environments get the app's extra permissions.</summary>
    internal const string HostAccessWarning = "A preview or an environment runs whatever its branch holds, with the app's extra permissions. " +
        "Turn this on only if you trust everyone who can push a branch to the repo.";

    /// <summary>The Previews section's banner while each preview gets a copy of production's database.</summary>
    internal const string CopyWarning = "A copy holds whatever production's database holds, people's personal data too, and a preview runs a pull request's code with it. " +
        "Choose it only when everyone who can open a pull request may see that data. A pull request from a fork gets an empty one unless forks' previews get secrets.";

    [McpServerTool(Name = "add_database", Title = "Add a database", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Gives the app a database of its own, as its Settings tab › Databases does: a Postgres database and role on a Postgres server, a MySQL or MariaDB " +
        "database and a user that reaches only it on a MySQL or MariaDB server, a MongoDB database and a user with readWrite on it alone on a MongoDB server, a Redis of its own, " +
        "or file storage (an S3 bucket of its own on Gitberth's file storage server, with a key that reaches only it). " +
        "An app on a Proxmox server gets a Postgres or a Redis container of its own there instead, made by its next deploy (file storage is for apps on this host). " +
        "Its connection string goes in the variable (DATABASE_URL or REDIS_URL by default; file storage's are S3's: S3_ENDPOINT, S3_BUCKET, S3_ACCESS_KEY_ID, " +
        "S3_SECRET_ACCESS_KEY, the AWS SDK's and S3_FORCE_PATH_STYLE; an app's first MySQL or MariaDB database adds MYSQL_URL, MYSQL_HOST, MYSQL_PORT, MYSQL_USER, " +
        "MYSQL_PASSWORD and MYSQL_DATABASE; an app's first MongoDB database adds MONGODB_URI and MONGO_URL, the same mongodb:// URL), and the app is redeployed or " +
        "recreated with it. MySQL, MariaDB and MongoDB are for apps on this host. The connection string is never returned.")]
    public async Task<object> AddDatabase(
        [Description("The app: its key, name or number.")] string app,
        [Description("postgres, mysql, mariadb, mongodb, redis or storage (file storage).")] string kind,
        [Description("The variable the connection string goes in; DATABASE_URL for Postgres, REDIS_URL for Redis when left out. Not used for file storage.")] string? variable = null,
        [Description("Postgres, MySQL, MariaDB or MongoDB on this host: the server's container (list_databases lists them); the kind's default server when left out. Not used for an app on a Proxmox server.")] string? server = null,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var k = kind?.Trim().ToLowerInvariant() switch
        {
            "postgres" or "postgresql" or "pg" => DatabaseKind.Postgres,
            "redis" => DatabaseKind.Redis,
            "mysql" => DatabaseKind.MySql,
            "mariadb" or "maria" => DatabaseKind.MariaDb,
            "mongodb" or "mongo" => DatabaseKind.MongoDb,
            "storage" or "files" or "file storage" or "s3" => DatabaseKind.Storage,
            _ => throw new ToolError("kind is postgres, mysql, mariadb, mongodb, redis or storage."),
        };
        var done = await databases.AddAsync(view.Summary.Key, new DatabaseRequest(k, string.IsNullOrWhiteSpace(variable) ? DatabaseService.DefaultVariable(k) : variable.Trim(),
            (k is DatabaseKind.Postgres or DatabaseKind.MongoDb || MySqlSql.IsMySql(k)) && !string.IsNullOrWhiteSpace(server) ? server.Trim() : null), ct);
        if (!done.Ok) throw ToolError.Conflict(done.Message);
        return new { app = view.Summary.Title, database_id = done.DatabaseId, message = done.Message, deployment_id = done.DeploymentId };
    }

    [McpServerTool(Name = "remove_database", Title = "Remove a database", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Takes a database off the app, as Remove on its Settings tab › Databases does: its variable goes, and the app is redeployed or recreated without it. " +
        "With delete_data its data is deleted for good (only a database Gitberth made): then pass confirm with the app's name.")]
    public async Task<object> RemoveDatabase(
        [Description("The app: its key, name or number.")] string app,
        [Description("The database: its id (list_databases) or its variable (DATABASE_URL).")] string database,
        [Description("Delete its data too. Without it the data stays on the server.")] bool delete_data = false,
        [Description("With delete_data: the app's name, repeated, to show it's meant.")] string? confirm = null,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var appId = view.Summary.AppId ?? throw ToolError.NotFound($"{view.Summary.Title} has no databases.");
        var rows = await databases.RowsAsync(appId, ct);
        var wanted = database?.Trim() ?? "";
        var row = rows.FirstOrDefault(d => d.Id.ToString(CultureInfo.InvariantCulture) == wanted || string.Equals(d.Variable, wanted, StringComparison.Ordinal))
            ?? throw ToolError.NotFound($"{view.Summary.Title} has no database {database}: list_databases lists its databases.");
        if (delete_data) AgentContext.Confirm(confirm, view.Summary, "delete the data of a database of");
        var done = await databases.RemoveAsync(appId, row.Id, delete_data, ct);
        if (!done.Ok) throw ToolError.Conflict(done.Message);
        return new { app = view.Summary.Title, message = done.Message, deployment_id = done.DeploymentId };
    }

    [McpServerTool(Name = "set_file_storage_public", Title = "Let anyone read an app's files", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Turns \"Anyone can read its files\" on or off for the app's file storage, as its Settings tab › Databases does: on, anyone on the LAN reads (GET) " +
        "its files at the file storage server's address, the bucket and the file's key, without a key (never lists or writes them); off, only keys and presigned URLs do. " +
        "The app isn't deployed for it.")]
    public async Task<object> SetFileStoragePublic(
        [Description("The app: its key, name or number.")] string app,
        [Description("true: anyone can read its files; false: only the app (and presigned URLs).")] bool anyone,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var appId = view.Summary.AppId ?? throw ToolError.NotFound($"{view.Summary.Title} has no file storage.");
        var row = (await databases.RowsAsync(appId, ct)).FirstOrDefault(d => d.Kind == DatabaseKind.Storage)
            ?? throw ToolError.NotFound($"{view.Summary.Title} has no file storage: add_database with kind storage gives it some.");
        var done = await databases.SetPublicAsync(appId, row.Id, anyone, ct);
        if (!done.Ok) throw ToolError.Conflict(done.Message);
        var listed = (await databases.ListAsync(appId, sizes: false, ct)).FirstOrDefault(d => d.Id == row.Id);
        return new { app = view.Summary.Title, bucket = row.Name, @public = anyone, public_url = anyone ? listed?.PublicUrl : null, message = done.Message };
    }

    [McpServerTool(Name = "create_deploy_hook", Title = "Create a deploy hook", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Makes a deploy hook for the app, as its Settings tab › Deploy hooks does: a secret URL that deploys it (a Git or Compose app) or updates it (a registry image app) " +
        "when called with POST. The URL is returned this once: keep it as you would a password.")]
    public async Task<object> CreateDeployHook(
        [Description("The app: its key, name or number.")] string app,
        [Description("What will call it, like Contentful or Nightly build.")] string name,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var made = await hooks.CreateAsync(view.Summary.Key, name, ct);
        if (made.Problem is { } problem) throw ToolError.Conflict(problem);
        var hook = made.Hook!;
        var token = hook.Token ?? throw ToolError.Conflict("The hook was made, but its URL can't be read back.");
        var root = await ctx.RootAsync(ct);
        var publicHost = await domains.EnabledAsync(ct) ? await domains.WebhookHostAsync(ct) : null;
        return new
        {
            app = view.Summary.Title,
            hook_id = hook.Id,
            name = hook.Name,
            url = DeployHooks.LanUrl(root, token),
            public_url = publicHost is null ? null : DeployHooks.PublicUrl(publicHost, token),
            note = "Shown this once. A POST to the URL deploys the app; anyone with it can.",
        };
    }

    [McpServerTool(Name = "delete_deploy_hook", Title = "Delete a deploy hook", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Deletes one of the app's deploy hooks: its URL answers 404 from then on.")]
    public async Task<object> DeleteDeployHook(
        [Description("The app: its key, name or number.")] string app,
        [Description("The hook: its name or id (get_app lists them).")] string hook,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var appId = view.Summary.AppId ?? throw ToolError.NotFound($"{view.Summary.Title} has no deploy hooks.");
        var list = await hooks.ListAsync(appId, ct);
        var wanted = hook?.Trim() ?? "";
        var found = list.FirstOrDefault(h => h.Id.ToString(CultureInfo.InvariantCulture) == wanted || string.Equals(h.Name, wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw ToolError.NotFound($"{view.Summary.Title} has no deploy hook {hook}.");
        await hooks.DeleteAsync(appId, found.Id, ct);
        return new { app = view.Summary.Title, deleted = found.Name, message = $"Deleted the deploy hook {found.Name}: its URL answers 404 from now on." };
    }

    // ---- create ----

    private async Task<object> CreateFromImageAsync(string? name, string? image, IReadOnlyList<EnvVarInput>? env, bool wait, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(image)) throw new ToolError("Give the image, like nginx:1.27.");
        var draft = await creator.Value.DraftFromImageAsync(image.Trim(), AppSource.Registry, ct: ct);
        if (!string.IsNullOrWhiteSpace(name)) draft = draft with { Name = name.Trim() };
        if (env is { Count: > 0 })
        {
            var vars = draft.Settings.Env.ToList();
            var secret = draft.Options.SecretKeys.ToList();
            foreach (var v in env)
            {
                var key = v.Name?.Trim() ?? "";
                if (key.Length == 0) throw new ToolError("A variable needs a name.");
                vars.RemoveAll(e => e.Key == key);
                vars.Add(new EnvSetting(key, v.Value ?? "", Secret: v.Secret == true));
                if (v.Secret == true && !secret.Contains(key)) secret.Add(key);
            }
            draft = draft with { Settings = draft.Settings with { Env = vars }, Options = draft.Options with { SecretKeys = secret } };
        }
        var plan = await creator.Value.PlanAsync(draft, ct);
        if (!plan.CanCreate)
            throw new ToolError(plan.Problems.Count > 0 ? string.Join(" ", plan.Problems.Select(p => p.Message)) : "There isn't enough free disk space to pull it.");
        var job = creator.Value.Start(plan);
        if (!wait)
            return new { app = draft.Name, key = plan.Container, started = true, message = $"Creating {plan.Container}. {plan.Consequence} get_app shows it once it's made, or call again with wait." };
        if (await AgentContext.WaitAsync(job.Completion, ct) is not { } result)
            return new { app = draft.Name, key = plan.Container, still_running = true, message = $"Still creating {plan.Container} after 10 minutes: get_app shows it once it's made." };
        if (!result.Ok) throw ToolError.Conflict(result.Message);
        return new { app = draft.Name, key = result.Key, id = result.AppId, created = true, message = result.Message };
    }

    private async Task<object> CreateFromComposeAsync(string? name, string? yaml, string? webService, IReadOnlyList<EnvVarInput>? env, bool wait, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(yaml)) throw new ToolError("Give the whole Compose file in compose_yaml.");
        var info = ComposeFiles.Read(yaml);
        if (info.Error is { } error) throw new ToolError(error);
        var web = !string.IsNullOrWhiteSpace(webService) ? webService.Trim() : ComposeFiles.PickWeb(info.Services)?.Service ?? info.Services.FirstOrDefault()?.Name
            ?? throw new ToolError("The Compose file has no services.");
        if (ComposeApps.Problems(yaml, web) is { Count: > 0 } problems) throw new ToolError(string.Join(" ", problems));
        var appName = string.IsNullOrWhiteSpace(name) ? web : name.Trim();
        if (AppService.NameProblem(appName) is { } nameProblem) throw new ToolError(nameProblem);
        var port = info.Service(web) is { } s ? ComposeFiles.WebPortOf(s) : null;
        var values = (env ?? []).Where(v => !string.IsNullOrWhiteSpace(v.Name)).Select(v => new ComposeValue(v.Name.Trim(), v.Value ?? "", v.Secret == true)).ToList();
        var created = await compose.CreateInlineAsync(new InlineComposeApp(appName, yaml, web, port, values), deploy: true, ct);
        if (created.DeploymentId is int deployment && wait) return await ctx.WaitForDeployAsync(deployment, ct);
        return new
        {
            app = appName, key = created.Key, id = created.AppId, deployment_id = created.DeploymentId,
            message = created.DeploymentId is null ? $"Created {appName}." : $"Created {appName}: deploy #{created.DeploymentId} is queued.",
        };
    }

    // A template is installed as its page in New app installs it (TemplateInstaller): the app, its databases, its secrets
    // (made here, never returned), its domain, then its first deploy.
    private async Task<object> CreateFromTemplateAsync(string? name, string? id, IReadOnlyDictionary<string, JsonElement>? inputs, string? domain,
        IReadOnlyList<EnvVarInput>? env, bool wait, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ToolError("Say which template: its id, as list_templates gives it (like uptime-kuma).");
        var t = templates.Find(id.Trim().ToLowerInvariant()) ?? throw ToolError.NotFound($"There's no template {id.Trim()}. list_templates lists them.");
        var known = t.Inputs.Count == 0 ? "it has none" : "its inputs are " + string.Join(", ", t.Inputs.Select(i => i.Name));
        if (env is { Count: > 0 })
            throw new ToolError($"A template takes inputs, not env ({known}). Its other variables can be changed once it's installed, with set_env_vars.");
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in inputs ?? new Dictionary<string, JsonElement>())
        {
            var input = t.Inputs.FirstOrDefault(i => string.Equals(i.Name, key.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolError($"{t.Name} has no input {key}: {known}.");
            given[input.Name] = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                _ => throw new ToolError($"The input {input.Name} takes text, a number, or true or false."),
            };
        }
        var request = new TemplateRequest(t.Id, string.IsNullOrWhiteSpace(name) ? null : name.Trim(), given, string.IsNullOrWhiteSpace(domain) ? null : domain.Trim());
        var installed = await installer.InstallAsync(request, await ctx.LanHostAsync(ct), ct);
        if (!installed.Ok)
            throw new ToolError(installed.Message.Contains(TemplateInstaller.NoServer, StringComparison.Ordinal)
                ? $"{installed.Message} create_postgres_server sets one up."
                : installed.Message);
        if (installed.DeploymentId is int deployment && wait)
            return new { key = installed.Key, id = installed.AppId, template = t.Id, message = installed.Message, notes = t.Notes, deploy = await ctx.WaitForDeployAsync(deployment, ct) };
        return new { key = installed.Key, id = installed.AppId, template = t.Id, deployment_id = installed.DeploymentId, message = installed.Message, notes = t.Notes };
    }

    // A repo's app is made as Move in makes one: through GitAppFactory, over this tool's own services (a test's without
    // Railpack makes it without Railpack too).
    private GitAppFactory Factory => _factory ??= new GitAppFactory(apps, actions, catalog, git, analyzer, repoVariables, options, gitLab, railpack, gitHosts);
    private GitAppFactory? _factory;

    /// <param name="alwaysRailpack">build railpack: Railpack builds it, whatever Gitberth detects.</param>
    /// <param name="build">The new app's build settings (how a host it moves in from built it): the analysis uses them, and the app keeps them.</param>
    private async Task<object> CreateFromGitAsync(string? name, string? url, string? branch, string? subdirectory, bool? useCompose, bool alwaysRailpack,
        string? webService, IReadOnlyList<EnvVarInput>? env, bool wait, CancellationToken ct, Apps.BuildSettings? build = null)
    {
        GitAppMade made;
        try
        {
            made = await Factory.CreateAsync(new GitAppRequest
            {
                Name = name, Url = url, Branch = branch, Subdirectory = subdirectory, UseCompose = useCompose, AlwaysRailpack = alwaysRailpack,
                WebService = webService, Build = build,
                Variables = (env ?? []).Select(v => new GitAppVariable(v.Name?.Trim() ?? "", v.Value ?? "", v.Secret, v.BuildTime == true)).ToList(),
            }, ct);
        }
        catch (GitAppException ex)
        {
            throw Refused(ex);
        }
        var deployment = made.DeploymentId ?? throw new InvalidOperationException("The app's first deploy wasn't queued.");
        if (wait) return await ctx.WaitForDeployAsync(deployment, ct);
        var created = $"Created {made.Name}: deploy #{deployment} is queued (get_deployment follows it).";
        return new
        {
            app = made.Name, key = made.Key, id = made.AppId, deployment_id = deployment, compose = made.Compose ? true : (bool?)null,
            message = made.Starter ? $"{created} {Railpack.RailpackText.StarterNote}" : created,
        };
    }

    // The factory's refusal as create_app's error, with the status it always had.
    private static ToolError Refused(GitAppException ex) => ex.Kind switch
    {
        GitAppRefusal.NotFound => ToolError.NotFound(ex.Message),
        GitAppRefusal.Conflict => ToolError.Conflict(ex.Message),
        _ => new ToolError(ex.Message),
    };

    /// <summary>
    /// How create_app builds a repo's app, as New app chooses it (<see cref="GitAppFactory.ChooseBuilderAsync"/>), its
    /// refusal a ToolError.
    /// </summary>
    /// <returns>The detection to create the app with, its Build, and whether Railpack was asked.</returns>
    internal static async Task<(DetectionResult Detection, DockerfileMode Mode, bool Tried)> ChooseBuilderAsync(Railpack.IRailpackPlanner planner, bool alwaysRailpack,
        DetectionResult detection, string dir, string appDir, string folder, IReadOnlyList<Docker.EnvValue> env, CancellationToken ct)
    {
        try
        {
            return await GitAppFactory.ChooseBuilderAsync(planner, alwaysRailpack, detection, dir, appDir, folder, env, ct);
        }
        catch (GitAppException ex)
        {
            throw new ToolError(ex.Message);
        }
    }

    // ---- settings ----

    private async Task<SettingsView> LoadAsync(AppView view, CancellationToken ct) =>
        await settings.LoadAsync(view.Summary.Key, ct) ?? throw ToolError.NotFound($"There's no app called {view.Summary.Key}.");

    /// <summary>
    /// The image an app is to run, as the Settings tab takes it: a reference Docker takes, pulled first (with the app's
    /// registry sign-in) when the host doesn't have it, as the tab's Pull it does; the plan then checks the rest (the database
    /// guard among it). Refused where the tab's Image field is read-only.
    /// </summary>
    private async Task<string> ImageToRunAsync(AppView view, SettingsView loaded, string image, CancellationToken ct)
    {
        var title = view.Summary.Title;
        if (loaded.Access.ReadOnly.Contains(SettingField.Image))
            throw ToolError.Conflict(loaded.Access.Recreate ?? $"Gitberth doesn't change {title}'s image.");
        var wanted = image.Trim();
        if (Images.ImageReference.Parse(wanted) is null) throw new ToolError(Images.ImageService.NotAReference(wanted));
        if (Images.ImageReference.Same(wanted, loaded.Container.Image) || await images.InspectAsync(wanted, ct) is not null) return wanted;
        var pull = images.StartPull(wanted, registryId: loaded.Options.RegistryId);
        if (await AgentContext.WaitAsync(pull.Completion, ct) is not { } pulled)
            throw ToolError.Conflict($"Still pulling {wanted} after 10 minutes: call again once it's pulled (list_images shows it then).");
        if (!pulled.Ok) throw ToolError.Conflict(pulled.Message);
        return wanted;
    }

    /// <summary>The page's Apply: the plan, its refusals, then the change (and, asked, its end).</summary>
    private async Task<object> ApplyEditAsync(AppView view, SettingsEdit edit, ApplyTiming timing, bool wait, CancellationToken ct)
    {
        var title = view.Summary.Title;
        var plan = await settings.PlanAsync(view.Summary.Key, edit, ct);
        if (plan.Lines.Count == 0) return new { app = title, changed = false, message = "Nothing to change: it's set so already." };
        if (plan.ComposeSnippet is { } yaml)
            throw ToolError.Conflict($"Compose created {title}, so the change goes in its Compose file: put this in the service's section, then run {plan.ComposeCommand ?? "docker compose up -d"} on the host.\n{yaml}");
        if (plan.Blocked is { } blocked) throw ToolError.Conflict(blocked);
        if (plan.Problems.Count > 0) throw new ToolError(string.Join(" ", plan.Problems.Select(p => p.Message)));
        var outcome = await settings.ApplyAsync(plan, timing, ct);
        if (outcome.Job is { } other && ChangeText.NotThisChange(other, plan.Change, title) is { } refused) throw ToolError.Conflict(refused);
        if (!outcome.Ok)
            throw ToolError.Conflict(outcome.Problems is { Count: > 0 } problems ? string.Join(" ", problems.Select(p => p.Message)) : outcome.Message);
        // The plan's lines are masked: a secret's value is never in them.
        var changes = plan.Lines.Select(l => new { setting = l.Label, before = l.Before, after = l.After, how = l.How.ToString() }).ToList();
        if (wait && outcome.DeploymentId is int deployment)
            return new { app = title, changed = true, changes, deploy = await ctx.WaitForDeployAsync(deployment, ct) };
        if (wait && outcome.Job is { } job)
        {
            if (await AgentContext.WaitAsync(job.Completion, ct) is not { } result)
                return new { app = title, changed = true, changes, still_running = true, container = job.Container, message = $"It's still going after 10 minutes: get_app shows how {title} ends up." };
            return new { app = title, changed = result.Ok, changes, outcome = result.Outcome.ToString(), message = result.Message };
        }
        return new { app = title, changed = true, changes, message = outcome.Message, deployment_id = outcome.DeploymentId, consequence = plan.Consequence };
    }

    private async Task<object> SetPortsAsync(AppView view, IReadOnlyList<PortInput> ports, bool wait, CancellationToken ct)
    {
        var rows = ports.Select(p => new PortRow
        {
            ContainerPort = p.ContainerPort,
            HostPort = p.HostPort,
            Protocol = string.IsNullOrWhiteSpace(p.Protocol) ? "tcp" : p.Protocol.Trim().ToLowerInvariant(),
            Access = AccessOf(p.Access),
            IsWeb = p.Web == true,
        }).ToList();
        foreach (var row in rows.Where(r => r.HostPort is null && r.Access != PortAccess.Internal && r.ContainerPort is not null))
            row.HostPort = await apps.SuggestHostPortAsync(row.ContainerPort!.Value, row.Protocol, view.Summary.AppId,
                rows.Where(o => o != row && o.HostPort is not null).Select(o => o.HostPort!.Value), ct);
        var appId = view.Summary.AppId ?? (await catalog.AdoptAsync(view.Summary.Key, ct)).Id;
        var stored = await apps.GetAsync(appId, ct);
        var saved = await actions.ApplyPortsAsync(appId, rows, stored is null ? null : AppSettingsModel.PortsKey(stored.Ports), applyNow: true, ct);
        if (!saved.Ok) throw new ToolError(string.Join(" ", saved.Problems.Select(p => p.Message)));
        if (wait && saved.DeploymentId is int deployment) return new { ports = "saved", deploy = await ctx.WaitForDeployAsync(deployment, ct) };
        return new { ports = "saved", restarts = saved.NeedsRestart, deployment_id = saved.DeploymentId };
    }

    private static PortAccess AccessOf(string? access) => access?.Trim().Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant() switch
    {
        null or "" or "lan" => PortAccess.Lan,
        "host_only" or "hostonly" or "host" => PortAccess.HostOnly,
        "internal" or "none" => PortAccess.Internal,
        _ => throw new ToolError("A port's access is lan, host_only or internal."),
    };

    // A scope as the tools take it: all, production, preview, or one of the app's environments by its name (environment:staging too).
    private static (EnvScope Scope, string Environment) Scope(string? scope, bool git, IReadOnlyList<string>? environments = null)
    {
        var text = scope?.Trim().ToLowerInvariant() ?? "";
        if (text.StartsWith("environment:", StringComparison.Ordinal) || text.StartsWith("env:", StringComparison.Ordinal)) text = text[(text.IndexOf(':') + 1)..].Trim();
        (EnvScope, string) parsed = text switch
        {
            "" or "all" => (EnvScope.All, ""),
            "production" or "prod" => (EnvScope.Production, ""),
            "preview" or "previews" => (EnvScope.Preview, ""),
            _ when environments?.Contains(text) == true => (EnvScope.Environment, text),
            _ => throw new ToolError(environments is { Count: > 0 } names
                ? $"A variable's scope is all, production, preview, or one of the app's environments: {string.Join(", ", names)}."
                : "A variable's scope is all, production or preview (or an environment's name, once the app has one: add_environment)."),
        };
        if (!git && parsed.Item1 != EnvScope.All) throw new ToolError("Only Git apps have production, preview and environment scopes.");
        return parsed;
    }

    [McpServerTool(Name = "add_environment", Title = "Add an environment", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Adds an environment that lasts to a Git app, like Add environment on its Environments tab: staging, qa and the like. It follows a branch (or the " +
        "newest of the branches a pattern such as release/* matches), deploys on every push to it with the app's settings (build filters, ignored build step, " +
        "Wait for checks), never expires, and has its own container, LAN port, domain (under the app's main one when domains are on), site name, variables " +
        "(set_env_vars with its name as the scope) and database. Its first deploy starts at once.")]
    public async Task<object> AddEnvironment(
        [Description("The app: its key, name or number.")] string app,
        [Description("The environment's name: lower-case letters, digits and '-', like staging.")] string name,
        [Description("The branch it follows, like staging, or a pattern like release/* (not the app's production branch).")] string branch,
        [Description("What it gets for its database: none (none of its own), empty (an empty one of its own, the default) or copy (a copy of production's).")] string? database = null,
        [Description("Its name under the sites' domain (inkwell-staging), when sites have a domain; empty for none.")] string? site_name = null,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(app, ct);
        var row = view.Row is { Source: AppSource.Git, ParentAppId: null } r ? r : throw ToolError.Conflict($"{view.Summary.Title} isn't a Git app, so it has no environments.");
        var mode = database?.Trim().ToLowerInvariant() switch
        {
            null or "" or "empty" => PreviewDatabaseMode.Empty,
            "none" or "off" => PreviewDatabaseMode.Off,
            "copy" or "copy-of-production" => PreviewDatabaseMode.CopyOfProduction,
            _ => throw new ToolError("database is none, empty or copy."),
        };
        var request = new EnvironmentRequest(name ?? "", branch ?? "", mode);
        var added = environments is not null ? await environments.AddAsync(row.Id, request, site_name, ct) : await previews.AddEnvironmentAsync(row.Id, request, ct);
        if (added.Problem is { } problem) throw ToolError.Conflict(problem);
        var key = (await apps.GetAsync(added.AppId!.Value, ct))?.ContainerName;
        return new
        {
            app = view.Summary.Title, environment = EnvironmentNames.Normalize(name), key, id = added.AppId, warning = added.Warning,
            message = $"Added the environment {EnvironmentNames.Normalize(name)}: it follows {branch!.Trim()} and its first deploy starts in a moment. list_environments shows it.",
        };
    }

    [McpServerTool(Name = "remove_environment", Title = "Remove an environment", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [ToolAccess(ApiAccess.Admin)]
    [Description("Removes one of a Git app's environments, like Remove on its Environments tab: its container, images, volumes, own databases with their data, " +
        "domain, and the app's variables scoped to it. Production isn't touched. Pass confirm with the environment's name.")]
    public async Task<object> RemoveEnvironment(
        [Description("The environment: its key (from list_environments) or number.")] string environment,
        [Description("The environment's name (staging), repeated, to show it's meant.")] string? confirm = null,
        CancellationToken ct = default)
    {
        var view = await ctx.AppAsync(environment, ct);
        if (view.Row is not { IsPreview: true } row || await previews.OfAsync(row.Id, ct) is not { Info.IsEnvironment: true } of)
            throw new ToolError($"{view.Summary.Title} isn't an environment: list_environments lists an app's.");
        if (!string.Equals(confirm?.Trim(), of.Info.Environment, StringComparison.OrdinalIgnoreCase) && !string.Equals(confirm?.Trim(), view.Summary.Key, StringComparison.Ordinal))
            throw new ToolError($"To remove the {of.Info.Environment} environment of {of.ParentName}, pass confirm: \"{of.Info.Environment}\" (its name), to show it's meant.");
        await previews.RemoveEnvironmentAsync(row.Id, ct);
        return new { app = of.ParentName, removed = of.Info.Environment, message = $"Removed the {of.Info.Environment} environment of {of.ParentName}." };
    }

    private static PreviewDatabaseMode DatabasesOf(string databases) => databases.Trim().Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant() switch
    {
        "none" or "off" => PreviewDatabaseMode.Off,
        "empty" => PreviewDatabaseMode.Empty,
        "copy_of_production" or "copy" or "copyofproduction" => PreviewDatabaseMode.CopyOfProduction,
        _ => throw new ToolError("databases is none, empty or copy_of_production."),
    };

    private static ChecksMode ChecksModeOf(string value) => value.Trim().ToLowerInvariant() switch
    {
        "off" or "none" => ChecksMode.Off,
        "all" => ChecksMode.All,
        "named" or "these" => ChecksMode.Named,
        _ => throw new ToolError("wait_for_checks is off, all or named."),
    };

    // rolling_releases' words: on or off, and by hand.
    private static (bool On, bool Manual) RollingOf(string value) => value.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_') switch
    {
        "off" => (false, false),
        "automatic" or "auto" => (true, false),
        "by_hand" or "manual" => (true, true),
        _ => throw new ToolError("rolling_releases is off, automatic or by_hand."),
    };

    private static UpdatePolicy BaseImagesOf(string value) => value.Trim().ToLowerInvariant() switch
    {
        "rebuild" or "auto" or "automatic" => UpdatePolicy.Auto,
        "notify" or "tell_me" => UpdatePolicy.Notify,
        "off" => UpdatePolicy.Off,
        _ => throw new ToolError("base_image_updates is rebuild, notify or off."),
    };

    private static UpdatePolicy UpdatesOf(string updates) => updates.Trim().ToLowerInvariant() switch
    {
        "off" or "when_i_ask" or "manual" => UpdatePolicy.Off,
        "notify" or "tell_me" => UpdatePolicy.Notify,
        "auto" or "automatic" or "automatically" => UpdatePolicy.Auto,
        _ => throw new ToolError("updates is off, notify or auto."),
    };

    private static string RestartOf(string policy) => policy.Trim().ToLowerInvariant() switch
    {
        "no" or "never" => "no",
        "always" => "always",
        "unless-stopped" or "unless_stopped" => "unless-stopped",
        "on-failure" or "on_failure" => "on-failure",
        _ => throw new ToolError("restart_policy is no, always, unless-stopped or on-failure."),
    };

    // A Git app's Build: what Gitberth detects (else Railpack), or always Railpack. A custom Dockerfile is the Settings tab's to write.
    private static DockerfileMode BuildOf(string build) => build.Trim().ToLowerInvariant() switch
    {
        "auto" => DockerfileMode.Auto,
        "railpack" => DockerfileMode.Railpack,
        "custom" => throw new ToolError("build is auto or railpack: a custom Dockerfile is written in the app's Settings tab."),
        _ => throw new ToolError("build is auto or railpack."),
    };
}
