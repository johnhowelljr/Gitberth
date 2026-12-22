using System.Formats.Tar;
using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Previews;

namespace Gitberth.Tests;

/// <summary>
/// vercel.json's build switches on their own: what Gitberth reads (ignoreCommand, git.deploymentEnabled, the older
/// github.enabled), how a branch is matched (names, minimatch globs, several rules), what the app keeps, the ignored build
/// step's command, variables, container and checkout, the previews a turned-off branch doesn't get, the setting's change
/// lines and checks, and GitHub's status for the new skips.
/// </summary>
public sealed class VercelBuildSwitchesTests
{
    private static VercelGit Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return VercelGit.From(doc.RootElement);
    }

    // ---- What's read ----

    [Fact]
    public void Ignore_command_and_deployment_enabled_are_read_and_kept_in_vercel_jsons_shape()
    {
        var git = Read("""{ "ignoreCommand": "  git diff --quiet HEAD^ HEAD ./  ", "git": { "deploymentEnabled": { "dev": false, "internal-*": false, "main": true } } }""");

        Assert.Equal("git diff --quiet HEAD^ HEAD ./", git.IgnoreCommand);
        Assert.Null(git.AllDeploy);
        Assert.Equal([new BranchRule("dev", false), new BranchRule("internal-*", false), new BranchRule("main", true)], git.Branches);
        var kept = VercelGit.FromJson(git.ToJson());
        Assert.Equal((git.IgnoreCommand, git.AllDeploy), (kept.IgnoreCommand, kept.AllDeploy));
        Assert.Equal(git.Branches, kept.Branches);
    }

    [Theory]
    [InlineData("""{ "git": { "deploymentEnabled": false } }""", false)]
    [InlineData("""{ "git": { "deploymentEnabled": true } }""", true)]
    [InlineData("""{ "github": { "enabled": false } }""", false)]
    [InlineData("""{ "github": { "enabled": true } }""", null)]
    [InlineData("""{ "github": { "silent": true } }""", null)]
    [InlineData("""{ "git": { "deploymentEnabled": "no" } }""", null)]
    public void Deployment_enabled_true_or_false_and_the_older_github_enabled(string json, bool? all)
    {
        Assert.Equal(all, Read(json).AllDeploy);
    }

    [Fact]
    public void Nothing_set_is_empty_and_kept_as_nothing()
    {
        var git = Read("""{ "ignoreCommand": "  ", "git": { "deploymentEnabled": { "dev": "off" } }, "buildCommand": "npm run build" }""");

        Assert.True(git.IsEmpty);
        Assert.Null(git.ToJson());
        Assert.True(VercelGit.FromJson(null).IsEmpty);
        Assert.True(VercelGit.FromJson("not json").IsEmpty);
        Assert.True(git.Deploys("main"));
    }

    [Fact]
    public void A_vercel_json_that_describes_another_folder_says_nothing_for_this_one()
    {
        var dir = Directory.CreateTempSubdirectory("gitberth-vg-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "vercel.json"), """{ "rootDirectory": "web", "ignoreCommand": "exit 0" }""");
            Assert.True(VercelGit.Load(dir).IsEmpty);
            File.WriteAllText(Path.Combine(dir, "vercel.json"), """{ "ignoreCommand": "exit 0" }""");
            Assert.Equal("exit 0", VercelGit.Load(dir).IgnoreCommand);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Which branches deploy ----

    [Theory]
    // A name matches itself only.
    [InlineData("dev", "dev", true)]
    [InlineData("dev", "dev2", false)]
    [InlineData("dev", "feature/dev", false)]
    // * is any characters but /, ** any at all, ? one.
    [InlineData("internal-*", "internal-tools", true)]
    [InlineData("internal-*", "internal-", true)]
    [InlineData("internal-*", "internal/tools", false)]
    [InlineData("feature/*", "feature/login", true)]
    [InlineData("feature/*", "feature/login/v2", false)]
    [InlineData("feature/**", "feature/login/v2", true)]
    [InlineData("**", "any/branch/at/all", true)]
    [InlineData("v?", "v2", true)]
    [InlineData("v?", "v22", false)]
    // Classes, braces and a leading !.
    [InlineData("release-[0-9]*", "release-2026", true)]
    [InlineData("release-[0-9]*", "release-next", false)]
    [InlineData("release-[!0-9]*", "release-next", true)]
    [InlineData("{dev,staging}", "staging", true)]
    [InlineData("{dev,staging}", "main", false)]
    [InlineData("!main", "dev", true)]
    [InlineData("!main", "main", false)]
    // Other characters are themselves.
    [InlineData("deps.update+1", "deps.update+1", true)]
    [InlineData("deps.update", "depsXupdate", false)]
    // A broken pattern names only a branch of the very same name.
    [InlineData("release-[", "release-[", true)]
    [InlineData("{dev", "dev", false)]
    public void A_branch_matches_a_pattern_as_minimatch_has_it(string pattern, string branch, bool matches)
    {
        Assert.Equal(matches, BranchGlob.Matches(pattern, branch));
    }

    [Fact]
    public void Every_branch_deploys_unless_a_rule_turns_it_off_and_one_true_rule_is_enough()
    {
        var git = Read("""{ "git": { "deploymentEnabled": { "experiment-*": false, "*-dev": true } } }""");

        Assert.True(git.Deploys("main"));
        Assert.False(git.Deploys("experiment-1"));
        // Vercel's own example: a branch both rules match deploys.
        Assert.True(git.Deploys("experiment-my-branch-dev"));
        Assert.Equal("\"experiment-*\": false", git.OffBecause("experiment-1"));
        Assert.Null(git.OffBecause("main"));
        Assert.True(git.TurnsOff);
    }

    [Fact]
    public void False_turns_off_every_branch()
    {
        var git = Read("""{ "git": { "deploymentEnabled": false } }""");

        Assert.False(git.Deploys("main"));
        Assert.False(git.Deploys("feature/x"));
        Assert.Equal("\"deploymentEnabled\": false", git.OffBecause("main"));
    }

    [Fact]
    public void The_settings_tab_says_which_branches_dont_deploy_by_themselves()
    {
        Assert.Equal(["vercel.json: main doesn't deploy by itself (\"main\": false). Deploy by hand still builds.", "vercel.json: no previews of dev, internal-*."],
            Read("""{ "git": { "deploymentEnabled": { "main": false, "dev": false, "internal-*": false, "docs": true } } }""").Describe("main"));
        Assert.Equal(["vercel.json: no previews of dev."], Read("""{ "git": { "deploymentEnabled": { "dev": false } } }""").Describe("main"));
        Assert.Single(Read("""{ "git": { "deploymentEnabled": false } }""").Describe("main"));
        Assert.Empty(Read("""{ "ignoreCommand": "exit 1" }""").Describe("main"));
    }

    // ---- The ignored build step ----

    [Fact]
    public void Vercel_jsons_command_wins_over_the_apps_setting()
    {
        var setting = new BuildSettings { IgnoreCommand = "bash ignore.sh" };

        Assert.Equal(("npx turbo-ignore", true), IgnoredBuildStep.CommandFor(Read("""{ "ignoreCommand": "npx turbo-ignore" }"""), setting));
        Assert.Equal(("bash ignore.sh", false), IgnoredBuildStep.CommandFor(VercelGit.None, setting));
        Assert.Null(IgnoredBuildStep.CommandFor(VercelGit.None, new BuildSettings { IgnoreCommand = "   " }));
    }

    [Fact]
    public void Its_variables_are_the_apps_then_vercels_with_the_previous_commit()
    {
        var facts = new DeployFacts("orb.example.com", "acme", "orb", "feature/x", "abc1234", "Fix it", "Ada", new AppTraits("NEXT_PUBLIC_", true),
            Production: false, ProductionDomain: "orb.example.com", PullRequest: 7, Preview: true);

        var env = IgnoredBuildStep.Env(facts, "0001112", [new EnvValue("GREETING", "hi", false), new EnvValue("CI", "true", false)]);

        string? Of(string key) => env.SingleOrDefault(e => e.Key == key)?.Value;
        Assert.Equal("hi", Of("GREETING"));
        // The app's own value of a name wins.
        Assert.Equal("true", Of("CI"));
        Assert.Equal("1", Of("VERCEL"));
        Assert.Equal("preview", Of("VERCEL_ENV"));
        Assert.Equal(("feature/x", "abc1234", "0001112", "7"), (Of("VERCEL_GIT_COMMIT_REF"), Of("VERCEL_GIT_COMMIT_SHA"), Of("VERCEL_GIT_PREVIOUS_SHA"), Of("VERCEL_GIT_PULL_REQUEST_ID")));
        Assert.DoesNotContain(env, e => e.Key.StartsWith("NEXT_PUBLIC_", StringComparison.Ordinal) || e.Key is "AUTH_URL" or "NEXTAUTH_URL");
        // Nothing runs yet: no previous commit.
        Assert.DoesNotContain(IgnoredBuildStep.Env(facts, null, []), e => e.Key == "VERCEL_GIT_PREVIOUS_SHA");
    }

    [Fact]
    public void Its_container_runs_the_command_with_bash_in_the_apps_folder_sandboxed()
    {
        var body = IgnoredBuildStep.CreateBody("git diff --quiet HEAD^ HEAD -- .", "apps/web/", [new EnvValue("VERCEL", "1", false), new EnvValue("TOKEN", "s3cret", true)]);

        Assert.Equal(IgnoredBuildStep.Image, (string?)body["Image"]);
        Assert.StartsWith("node@sha256:", IgnoredBuildStep.Image);
        Assert.Equal(["/bin/bash", "-c"], body["Entrypoint"]!.AsArray().Select(n => (string?)n));
        Assert.Equal(["git diff --quiet HEAD^ HEAD -- ."], body["Cmd"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("/vercel/path0/apps/web", (string?)body["WorkingDir"]);
        Assert.Equal(["VERCEL=1", "TOKEN=s3cret"], body["Env"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("ignore-step", (string?)body["Labels"]![HostScanHelper.Label]);
        var host = body["HostConfig"]!;
        Assert.Equal("bridge", (string?)host["NetworkMode"]);
        Assert.Equal(["no-new-privileges"], host["SecurityOpt"]!.AsArray().Select(n => (string?)n));
        Assert.Equal(["ALL"], host["CapDrop"]!.AsArray().Select(n => (string?)n));
        Assert.True((long)host["Memory"]! > 0);
        Assert.Equal(512, (int)host["PidsLimit"]!);
        Assert.Null(host["PortBindings"]);
        Assert.Equal("/vercel/path0", (string?)IgnoredBuildStep.CreateBody("exit 0", "", [])["WorkingDir"]);
    }

    [Fact]
    public void The_checkout_goes_in_under_vercel_path0_with_its_history_owned_by_root()
    {
        var dir = Directory.CreateTempSubdirectory("gitberth-tar-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, ".git", "objects"));
            File.WriteAllText(Path.Combine(dir, ".git", "HEAD"), "ref: refs/heads/main\n");
            Directory.CreateDirectory(Path.Combine(dir, "apps", "web"));
            File.WriteAllText(Path.Combine(dir, "apps", "web", "index.html"), "<p>hi</p>");
            using var tar = new MemoryStream();

            IgnoredBuildStep.WriteTar(dir, tar);

            tar.Position = 0;
            using var reader = new TarReader(tar);
            var entries = new List<TarEntry>();
            while (reader.GetNextEntry() is { } e) entries.Add(e);
            var names = entries.Select(e => e.Name).ToList();
            Assert.Equal(["vercel/", "vercel/path0/"], names.Take(2));
            Assert.Contains("vercel/path0/.git/HEAD", names);
            Assert.Contains("vercel/path0/.git/objects/", names);
            Assert.Contains("vercel/path0/apps/web/index.html", names);
            Assert.All(entries, e => Assert.Equal((0, 0), (e.Uid, e.Gid)));
            var page = entries.Single(e => e.Name == "vercel/path0/apps/web/index.html");
            Assert.Equal("<p>hi</p>", new StreamReader(page.DataStream!).ReadToEnd());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- Previews of a branch turned off ----

    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private static PreviewPlan Plan(VercelGit switches, IReadOnlyList<RemoteBranch> branches, IReadOnlyList<PullRequestInfo>? pulls, IReadOnlyList<ExistingPreview>? existing = null) =>
        PreviewPlanner.Plan(new PreviewSettingsFacts(PreviewMode.PullRequestsAndBranches, "main", Forks: false, ExpiryDays: 7, switches), branches, pulls, [],
            existing ?? [], new Dictionary<string, string> { [PreviewPlanner.BaselineKey] = "1" }, Now);

    [Fact]
    public void A_branch_vercel_json_turns_off_gets_no_preview_of_its_own_or_of_its_pull_request()
    {
        var switches = Read("""{ "git": { "deploymentEnabled": { "internal-*": false, "dev": false } } }""");
        var branches = new List<RemoteBranch> { new("main", "a1"), new("dev", "b2"), new("internal-tools", "c3"), new("feature", "d4") };
        var pulls = new List<PullRequestInfo> { new(5, "Tools", "internal-tools", "c3", false), new(6, "Feature", "feature", "d4", false) };

        var plan = Plan(switches, branches, pulls);

        var made = Assert.Single(plan.Create);
        Assert.Equal((PreviewKind.PullRequest, "feature", 6), (made.Kind, made.Branch, made.PullRequest));
    }

    [Fact]
    public void A_preview_of_a_branch_turned_off_goes_and_says_why()
    {
        var switches = Read("""{ "git": { "deploymentEnabled": { "dev": false } } }""");
        var existing = new List<ExistingPreview>
        {
            new(10, PreviewKind.Branch, "dev", null, null, "b2", false, Now),
            new(11, PreviewKind.Branch, "feature", null, null, "d4", false, Now),
        };

        var plan = Plan(switches, [new("main", "a1"), new("dev", "b2"), new("feature", "d4")], [], existing);

        var gone = Assert.Single(plan.Remove);
        Assert.Equal((10, "vercel.json turns off automatic deploys of dev"), (gone.AppId, gone.Reason));
        Assert.Empty(plan.Update);
    }

    [Fact]
    public void Deployment_enabled_false_makes_no_previews_at_all()
    {
        var plan = Plan(Read("""{ "git": { "deploymentEnabled": false } }"""), [new("main", "a1"), new("feature", "d4")],
            [new PullRequestInfo(6, "Feature", "feature", "d4", false)]);

        Assert.Empty(plan.Create);
    }

    // ---- The setting ----

    private static GitOptions Options(string? ignore) =>
        new("main", null, DockerfileMode.Auto, null, null, AutoDeploy: true, VercelVariables: true, Build: new BuildSettings { BuildCommand = "npm run build", IgnoreCommand = ignore });

    [Fact]
    public void A_change_to_the_ignored_build_step_needs_no_build_and_says_so()
    {
        var lines = AppSettingsService.GitLines(Options(null), Options("bash ignore.sh")).ToList();

        var line = Assert.Single(lines);
        Assert.Equal(("Ignored build step", "none", "bash ignore.sh", ApplyKind.Gitberth), (line.Label, line.Before, line.After, line.How));
        Assert.Empty(AppSettingsService.GitProblems(Options(null), Options("bash ignore.sh")));
    }

    [Fact]
    public void An_ignored_build_step_on_several_lines_or_too_long_is_refused()
    {
        Assert.Contains("must be one line", Assert.Single(AppSettingsService.GitProblems(Options(null), Options("echo a\nexit 0"))).Message);
        Assert.Contains("too long", BuildSettingsRules.IgnoreProblem(new string('x', VercelGit.MaxCommand + 1)));
        Assert.Null(BuildSettingsRules.IgnoreProblem(null));
    }

    [Fact]
    public void The_draft_counts_the_step_under_the_source_section_never_as_a_build_change()
    {
        var draft = GitOptionsDraft.From(Options("exit 1"));
        Assert.Equal("exit 1", draft.IgnoreCommand);

        draft.IgnoreCommand = "  bash ignore.sh ";

        Assert.True(draft.IgnoreCommandChanged);
        Assert.False(draft.BuildChanged);
        Assert.False(draft.NeedsBuild);
        Assert.True(draft.SourceDirty);
        Assert.Equal(("bash ignore.sh", "npm run build"), (draft.ToOptions().Build!.IgnoreCommand, draft.ToOptions().Build!.BuildCommand));
        draft.IgnoreCommand = "echo a\nb";
        Assert.Contains("one line", draft.IgnoreCommandProblem);
    }

    [Fact]
    public void Build_settings_keep_the_step_in_their_json()
    {
        var json = BuildSettings.ToJson(new BuildSettings { IgnoreCommand = " exit 0 " });

        Assert.Equal("""{"ignoreCommand":"exit 0"}""", json);
        Assert.Equal("exit 0", BuildSettings.FromJson(json).IgnoreCommand);
        Assert.False(BuildSettings.FromJson(json).IsEmpty);
    }

    // ---- GitHub's status ----

    [Theory]
    [InlineData(SkipKind.Ignored, "Skipped: the ignored build step said to skip it")]
    [InlineData(SkipKind.TurnedOff, "Skipped: vercel.json turns off automatic deploys of the branch")]
    [InlineData(SkipKind.Asked, "Skipped: the commit asked not to be deployed")]
    [InlineData(SkipKind.Filtered, "Skipped: nothing the app builds from changed")]
    public void A_skipped_commit_tells_github_why_as_a_success(SkipKind kind, string text)
    {
        var status = GitHubReports.Status(DeployStatus.Skipped, null, "gitberth/orb", null, "https://gitberth.example.com/log", preview: false, kind);

        Assert.Equal(("success", text), (status.State, status.Description));
    }
}
