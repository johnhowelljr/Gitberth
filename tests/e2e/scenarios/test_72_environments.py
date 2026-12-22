"""Scenario 72: an environment that lasts (staging).

An app made from the test app (its main says "production"), with a branch "staging". On its Environments tab, Add
environment (staging, following the branch staging) makes the environment; on the Environment tab E2E_TIER gets a value
for every deploy and one for staging.
- Its first deploy builds staging's commit; a push to staging deploys the environment only: production isn't deployed.
- It answers on its own LAN address with staging's code, its own E2E_TIER, VERCEL_ENV=preview and VERCEL_TARGET_ENV=staging,
  while production keeps production's.
- Its own page has the environment's banner; the Environments tab lists it, Ready, with its commit.
- Promote (the Environments tab's menu) builds that commit as production, with production's variables.
"""
import re

from e2e.wait import until
from test_02_pull_request_previews import new_app, unique, wait_deployed
from test_04_preview_limit import answer_dialog, menu_item, read_dialog
from test_09_scoped_variables import add_variable, open_environment, wait_bar
from test_10_build_time_secrets import apply_and_follow


def environment_row(gitberth, parent_id, name):
    """The parent's environment of that name: its Apps row with its Previews row's Environment, Branch and Pattern."""
    return gitberth.db.one(
        "SELECT a.*, p.Environment AS Environment, p.Branch AS FollowsBranch, p.Pattern AS Pattern, p.Kind AS Kind"
        " FROM Previews p JOIN Apps a ON a.Id = p.AppId WHERE p.ParentAppId = ? AND p.Environment = ?", parent_id, name)


def served(gitberth, app_id):
    url = gitberth.lan_url(app_id)
    return gitberth.wait_answers(url, "/env"), gitberth.wait_answers(url, "/").get("marker")


def test_environments(page, gitberth, github, apps, scenario):
    repo, app, production = new_app(page, gitberth, github, apps.track, unique("env"))
    repo.create_branch("staging")
    first = repo.commit({"marker.txt": "staging one"}, branch="staging", message="Staging's first commit")["sha"]

    # ---- Variables: one for every deploy, and staging's own (saved before the environment exists, so its first deploy has it) ----
    # The scope picker offers an environment once the app has it: the environment is added first, its first deploy waited for.
    gitberth.open(page, f"/apps/{app.key}/environments")
    card = page.locator("section.gb-card", has=page.locator(".gb-card-title", has_text="Environments"))
    card.wait_for()
    assert "Production" in card.inner_text() and "No environments yet" in card.inner_text(), card.inner_text()
    card.get_by_role("button", name="Add environment").click()
    dialog = page.locator(".mud-dialog")
    dialog.wait_for()
    assert dialog.locator("#gb-env-name").input_value() == "staging"
    assert dialog.locator("#gb-env-branch").input_value() == "staging"
    dialog.get_by_role("button", name="Add environment").click()
    dialog.wait_for(state="detached")

    env = until(lambda: environment_row(gitberth, app.id, "staging"), 30, "the staging environment in Gitberth's database")
    assert (env["Kind"], env["FollowsBranch"], env["Pattern"], env["ParentAppId"], env["Slug"]) == ("Environment", "staging", None, app.id, f"{app.slug}-staging")
    assert env["AutoDeploy"] == 1
    deployed = wait_deployed(gitberth, env["Id"], first, timeout=420)
    assert deployed["Trigger"] in ("Poll", "Webhook"), deployed

    section = open_environment(page, gitberth, app)
    add_variable(page, "E2E_TIER", "everyone")
    add_variable(page, "E2E_TIER", "staging-tier", scope="Environment:staging")
    wait_bar(page, lambda line: bool(line), "the apply bar to say what applying does")
    # The value for every deploy is production's too: Apply redeploys it without a build, which is waited for.
    applied = apply_and_follow(page, gitberth)
    assert applied["Status"] == "Succeeded" and applied["AppId"] == app.id, applied
    until(lambda: {(v["Key"], v["Scope"]) for v in gitberth.db.query("SELECT Key, Scope, Environment FROM EnvVars WHERE AppId = ?", app.id)}
          >= {("E2E_TIER", "All"), ("E2E_TIER", "Environment")}, 60, "both values of E2E_TIER to be saved",
          seen=lambda: gitberth.db.query("SELECT Key, Scope, Environment FROM EnvVars WHERE AppId = ?", app.id))
    # The tab tags staging's own value with its name.
    section = open_environment(page, gitberth, app)
    until(lambda: section.locator(".gb-tag", has_text="staging").count() >= 1, 30, "staging's value to be tagged with its name",
          seen=section.inner_text)

    # ---- A push to staging deploys the environment only ----
    prod_last = gitberth.db.last_deployment_id(app.id)
    env_last = gitberth.db.last_deployment_id(env["Id"])
    second = repo.commit({"marker.txt": "staging two"}, branch="staging", message="Staging's second commit")["sha"]
    wait_deployed(gitberth, env["Id"], second, after=env_last, timeout=420)
    assert gitberth.db.last_deployment_id(app.id) == prod_last, "a push to staging deployed production"

    env_vars, marker = served(gitberth, env["Id"])
    assert marker == "staging two"
    assert gitberth.lan_url(env["Id"]) != gitberth.lan_url(app.id)
    expected = {"E2E_TIER": "staging-tier", "VERCEL_ENV": "preview", "VERCEL_TARGET_ENV": "staging", "VERCEL_GIT_COMMIT_REF": "staging",
                "VERCEL_GIT_COMMIT_SHA": second}
    assert {k: env_vars.get(k) for k in expected} == expected
    prod_vars, prod_marker = served(gitberth, app.id)
    assert prod_marker == "production"
    assert prod_vars.get("VERCEL_ENV") == "production" and prod_vars.get("VERCEL_TARGET_ENV") == "production"

    # ---- Where it shows: its own page, and the Environments tab ----
    gitberth.open(page, f"/apps/gb-{env['Slug']}")
    banner = page.locator(".gb-banner", has_text="environment of")
    banner.wait_for()
    assert banner.locator(".gb-banner-title").inner_text().strip() == f"The staging environment of {app.name}, following staging"
    tabs = gitberth.tabs(page)
    assert "Settings" not in tabs and "Environment" not in tabs, tabs

    gitberth.open(page, f"/apps/{app.key}/environments")
    row = page.locator(".gb-drow", has=page.locator("a", has_text=re.compile(r"^staging$")))
    row.wait_for()
    until(lambda: "Ready" in row.inner_text(), 90, "the environment's row to say Ready", seen=row.inner_text)
    assert second[:7] in row.inner_text(), row.inner_text()
    assert "1 variable of its own" in row.inner_text(), row.inner_text()

    # ---- Promote: production builds staging's commit with production's variables ----
    row.locator("button[aria-label='More for staging']").click()
    entry = menu_item(page, "Promote to production")
    entry.wait_for()
    entry.click()
    title, body, _ = read_dialog(page)
    assert title == "Promote staging to production?", title
    assert "production's variables" in body, body
    answer_dialog(page, "Promote")
    page.wait_for_url(re.compile(rf"/apps/{app.id}/deployments/\d+$"), timeout=60_000)
    promoted = wait_deployed(gitberth, app.id, second, after=prod_last, timeout=420)
    assert promoted["Trigger"] == "Promote", promoted
    prod_vars, prod_marker = served(gitberth, app.id)
    assert prod_marker == "staging two"
    assert (prod_vars.get("E2E_TIER"), prod_vars.get("VERCEL_ENV")) == ("everyone", "production")
    assert not gitberth.errors(page), f"the browser reported errors: {gitberth.errors(page)}"
