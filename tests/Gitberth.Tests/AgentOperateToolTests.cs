using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Previews;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>
/// The Operate tools an agent calls, as the buttons on an app's page do, on CT 101's containers: restart, start and stop
/// (and what refuses them), rolling a Git app back to a kept deploy or an image app to its image before, cancelling a
/// deploy, promoting a preview, checking for and applying updates, running a cron job now, and previews' mode.
/// </summary>
public sealed class AgentOperateToolTests
{
    [Fact]
    public async Task Restart_start_and_stop_go_through_the_pages_buttons_and_say_why_when_they_cant()
    {
        await using var page = new PageRig();
        Assert.Equal("Restarted orb.", (await page.OkAsync("restart_app", new { app = "orb" })).Str("message"));
        Assert.Contains(page.Rig.Engine.Writes, w => w.StartsWith("docker restart ", StringComparison.Ordinal) && w.EndsWith(" gb-orb", StringComparison.Ordinal));
        Assert.Equal("Started Kanban.", (await page.OkAsync("start_app", new { app = "kanban" })).Str("message"));

        // Gitberth's own container is never stopped from here.
        Assert.Equal((409, "Gitberth can't stop or remove its own container. Use docker compose on the host for that."),
            await page.RefusedAsync("stop_app", new { app = "gitberth", confirm = "gitberth" }));
        // Docker refusing the restart says so.
        page.Rig.Engine.Failing["restart"] = "Error response from daemon: container is marked for removal";
        var (status, error) = await page.RefusedAsync("restart_app", new { app = "orb" });
        Assert.Equal(409, status);
        Assert.Contains("container is marked for removal", error);
        // An app being deployed waits until that's done.
        await page.DeploymentAsync(page.Rig.KanbanId, DeployStatus.Building);
        Assert.Equal((409, "Kanban is being changed. Try again when that's done."), await page.RefusedAsync("restart_app", new { app = "kanban" }));
        Assert.Equal((409, "Kanban is being changed. Try again when that's done."), await page.RefusedAsync("rollback_app", new { app = "kanban", confirm = "Kanban", deployment_id = 1 }));
    }

    [Fact]
    public async Task A_git_app_goes_back_only_to_a_deploy_that_succeeded_and_whose_image_is_kept()
    {
        await using var page = new PageRig();
        Assert.Equal((400, "Say which deploy of orb to go back to: deployment_id, from list_deployments (one with can_roll_back)."),
            await page.RefusedAsync("rollback_app", new { app = "orb", confirm = "orb" }));
        Assert.Equal((404, "orb has no deploy #999."), await page.RefusedAsync("rollback_app", new { app = "orb", confirm = "orb", deployment_id = 999 }));
        var failed = await page.DeploymentAsync(page.Rig.OrbId, DeployStatus.Failed, "gitberth/orb:0aa1111");
        Assert.Equal((409, $"Deploy #{failed} didn't succeed, so there's nothing to go back to."),
            await page.RefusedAsync("rollback_app", new { app = "orb", confirm = "orb", deployment_id = failed }));
        var earlier = await page.DeploymentAsync(page.Rig.OrbId, DeployStatus.Succeeded, "gitberth/orb:0aa1111");
        Assert.Equal((409, $"Deploy #{earlier}'s image isn't on this host any more (only the last few are kept), or it's the one running now."),
            await page.RefusedAsync("rollback_app", new { app = "orb", confirm = "orb", deployment_id = earlier }));
        // Docker can't list the kept images: none is kept as far as anyone can tell.
        page.Rig.Engine.Tags.Add("gitberth/orb:0aa1111");
        page.Rig.Engine.BeforeCommand = line => line.StartsWith("image ls", StringComparison.Ordinal) ? Task.FromException(new IOException("docker isn't there")) : Task.CompletedTask;
        Assert.Equal(409, (await page.RefusedAsync("rollback_app", new { app = "orb", confirm = "orb", deployment_id = earlier })).Status);
        page.Rig.Engine.BeforeCommand = null;

        var back = await page.OkAsync("rollback_app", new { app = "orb", confirm = "orb", deployment_id = earlier });
        var id = back["deployment_id"]!.GetValue<int>();
        Assert.Equal(("Queued", $"Deploy #{id} is queued. get_deployment follows it, or call again with wait."), (back.Str("status"), back.Str("message")));
        Assert.EndsWith($"apps/{page.Rig.OrbId}/deployments/{id}", back.Str("page"));
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.Equal(DeployTrigger.Rollback, (await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id)).Trigger);
    }

    [Fact]
    public async Task An_image_app_goes_back_to_its_image_before_and_a_git_app_isnt_checked_for_updates()
    {
        await using var page = new PageRig();
        Assert.Equal((400, "postgres isn't deployed from a repo: leave deployment_id out to go back to the image it ran before its last update."),
            await page.RefusedAsync("rollback_app", new { app = "postgres", confirm = "postgres", deployment_id = 3 }));
        Assert.Equal((409, "There's no earlier image to go back to: Gitberth hasn't updated it."), await page.RefusedAsync("rollback_app", new { app = "postgres", confirm = "postgres" }));

        Assert.Equal((400, "orb is built or deployed by Gitberth: deploy_app brings it up to date."), await page.RefusedAsync("check_updates", new { app = "orb" }));
        Assert.Equal((400, "orb is built or deployed by Gitberth: deploy_app brings it up to date."), await page.RefusedAsync("apply_update", new { app = "orb" }));
        // The registry can't be asked here: the check says so.
        var checkedNow = await page.OkAsync("check_updates", new { app = "postgres" });
        Assert.Equal("postgres", checkedNow.Str("app"));
        Assert.False(checkedNow["available"]!.GetValue<bool>());
        var (status, body) = await page.CallAsync("apply_update", new { app = "postgres" });
        Assert.True(status is 200 or 409, body.ToJsonString());
    }

    [Fact]
    public async Task Cancel_promote_and_previews_mode_say_what_they_did_or_why_not()
    {
        await using var page = new PageRig();
        var cancel = await page.OkAsync("cancel_deploy", new { app = "orb" });
        Assert.Equal((false, "orb has no deploy running."), (cancel["cancelled"]!.GetValue<bool>(), cancel.Str("message")));
        Assert.Equal(409, (await page.RefusedAsync("cancel_deploy", new { app = "postgres" })).Status);

        Assert.Equal((400, "orb isn't a preview: list_previews lists an app's."), await page.RefusedAsync("promote_preview", new { preview = "orb" }));
        var preview = new AppDefinition
        {
            Name = "orb · PR #12", Slug = "orb-pr-12", Owner = "acme", Repo = "orb", Branch = "feature", ParentAppId = page.Rig.OrbId, AutoDeploy = false,
            CurrentCommit = "9e8d7c6b5a4f3e2d1c0b9a8f7e6d5c4b3a2f1e0d", CurrentImage = "gitberth/orb-pr-12:9e8d7c6",
        };
        var previewId = await page.Rig.AddAsync(preview);
        await page.Rig.AddAsync(new PreviewInfo { AppId = previewId, ParentAppId = page.Rig.OrbId, Kind = PreviewKind.PullRequest, PullRequest = 12, Branch = "feature" });
        page.Services.GetRequiredService<PreviewService>().ProductionHead = (_, _) => Task.FromResult<string?>("1d2948cc693a7e1f00112233445566778899aabb");
        var promoted = await page.OkAsync("promote_preview", new { preview = "orb-pr-12" });
        Assert.Equal("Queued", promoted.Str("status"));

        Assert.Equal((400, "mode is off, pull_requests or pull_requests_and_branches."), await page.RefusedAsync("set_previews", new { app = "orb", mode = "sometimes" }));
    }

    [Fact]
    public async Task A_cron_job_runs_now_when_the_app_has_it_and_otherwise_says_which_it_has()
    {
        await using var page = new PageRig();
        var labels = """{"gitberth.crons":"[{\"path\":\"/api/cron/cleanup\",\"schedule\":\"0 5 * * *\"}]"}""";
        var cli = new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args is ["image", "inspect", "--format", "{{json .Config.Labels}}", "gitberth/orb:1d2948c"]
                ? Task.FromResult(new ProcessResult(0, labels + "\n", ""))
                : page.Rig.Engine.RunAsync(args, options, ct),
        };
        page.Services.AddSingleton(cli);
        page.Http.Answer = request => request.RequestUri!.AbsolutePath == "/api/cron/cleanup" ? FakeHttp.Json("""{"ok":true}""") : FakeHttp.Json("{}", System.Net.HttpStatusCode.NotFound);

        // A container Gitberth keeps no row for, and an app whose image has none.
        Assert.Equal((409, "sample-index has no cron jobs."), await page.RefusedAsync("run_cron_now", new { app = "sample-index", path = "/api/cron/cleanup" }));
        Assert.Equal((404, "Kanban has no cron jobs."), await page.RefusedAsync("run_cron_now", new { app = "kanban", path = "/api/cron/cleanup" }));
        Assert.Equal((404, "orb has no cron job /api/cron/other: it has /api/cron/cleanup."), await page.RefusedAsync("run_cron_now", new { app = "orb", path = "/api/cron/other" }));

        var run = await page.OkAsync("run_cron_now", new { app = "orb", path = "/api/cron/cleanup" });
        Assert.Equal("/api/cron/cleanup", run.Str("path"));
        Assert.NotNull(run["succeeded"]);

        // A stopped app's jobs don't run until it's started.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == page.Rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
        Assert.Equal((409, "The app is stopped, so its jobs don't run until you start it."), await page.RefusedAsync("run_cron_now", new { app = "orb", path = "/api/cron/cleanup" }));
    }
}
