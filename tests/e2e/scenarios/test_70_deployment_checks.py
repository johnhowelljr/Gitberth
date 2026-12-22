"""Scenario 70: production waits for the commit's CI checks before going live (D2, Vercel's deployment checks).

- Wait for checks is set on the app's Settings tab (Source: These checks, named build), and saving it restarts and
  rebuilds nothing.
- A push is built, then waits: the deploy's row and page say where its check is (queued, then in progress), the old
  version keeps answering meanwhile, and Gitberth reads the commit's check runs from GitHub's API. Once the check passes,
  the new version goes live.
- Set with the HTTP API (update_app_settings, All checks) and shown by get_app: a push whose check fails ends Failed with
  why, never goes live, and the old version keeps answering.
- A GitLab project's push waits for the statuses its CI posts on the commit (Gitberth's own left out), and goes live once
  they passed.
"""
import json
import re

from e2e.net import call, get, get_json
from e2e.wait import until
from test_29_mcp import make_token
from test_02_pull_request_previews import unique
from test_33_gitlab import ensure_token, gl_on  # noqa: F401 - gl_on is a fixture


def marker_of(url):
    return (get_json(url.rstrip("/") + "/") or {}).get("marker")


def api(gitberth, token, tool, args):
    """POST /api/v1/tools/<tool>: (status, the JSON answer or the text)."""
    status, _, text = call("POST", gitberth.url(f"/api/v1/tools/{tool}"), body=args, headers={"Authorization": f"Bearer {token}"}, timeout=120)
    try:
        return status, json.loads(text)
    except ValueError:
        return status, text


def waiting_for(gitberth, app_id, after, text):
    """The app's deploy after `after` once its row says it waits for checks with `text` in the line; returns the row."""
    def said():
        d = gitberth.db.one("SELECT * FROM Deployments WHERE AppId = ? AND Id > ? ORDER BY Id DESC LIMIT 1", app_id, after)
        return d if d and d["WaitingFor"] and text in d["WaitingFor"] else None

    return until(said, 300, f"a deploy of app {app_id} to wait with {text!r}", interval=0.5,
                 seen=lambda: [{k: x[k] for k in ("Id", "Status", "WaitingFor", "Error")} for x in gitberth.db.deployments(app_id)[:2]])


def set_checks(gitberth, page, app, mode, names=None):
    """The Settings tab's Source section: Wait for checks set to off, all or named (with its names), then Apply, which
    says nothing restarts. Returns what the snackbar said."""
    gitberth.open(page, f"/apps/{app.key}/settings")
    section = page.locator("#sec-source")
    section.wait_for()
    section.locator(f"#set-checks [data-checks='{mode}']").click()
    if names is not None:
        section.locator("#set-check-names").fill(names)
    bar = page.locator(".gb-applybar")
    bar.wait_for()
    until(lambda: "nothing restarts" in bar.inner_text(), 30, "the apply bar to say nothing restarts", seen=bar.inner_text)
    bar.get_by_role("button", name=re.compile(r"^(Apply|Review and apply)$")).click()
    return gitberth.snackbar(page, "^Saved")


def test_a_push_waits_for_its_named_check_and_goes_live_once_it_passed(page, gitberth, github, apps, uniq, standins):
    repo = github.create_repo(uniq("ck"), files={"marker.txt": "checks v1"})
    app = apps.track(gitberth.create_git_app(page, repo.url))
    one = gitberth.wait_deploy(app.id, timeout=420)
    url = gitberth.lan_url(app.id)
    until(lambda: marker_of(url) == "checks v1", 60, "the first version to answer", seen=lambda: get(url))

    # Settings › Source: These checks, named as GitHub's pages show the job. Saved at once, nothing restarts.
    assert set_checks(gitberth, page, app, "named", "CI / build (push)") == "Saved."
    row = gitberth.db.app(app.slug)
    assert json.loads(row["ChecksGate"]) == {"mode": "named", "names": "CI / build (push)", "previews": False, "minutes": 60}, row["ChecksGate"]
    assert (row["ConfigChangePending"], row["RebuildPending"]) == (0, 0), row
    assert gitberth.db.last_deployment_id(app.id) == one["Id"]

    # A push: built, then it waits for its check, queued at first, while the old version keeps answering.
    since = standins.seq()
    sha = repo.commit({"marker.txt": "checks v2"}, message="Ship v2")["sha"]
    repo.set_check_run(sha, "build", "queued")
    repo.set_check_run(sha, "lint", "completed", "failure")
    queued = waiting_for(gitberth, app.id, one["Id"], "build (queued)")
    assert (queued["Status"], queued["CommitSha"]) == ("Building", sha), queued
    assert marker_of(url) == "checks v1"

    gitberth.open(page, f"/apps/{app.id}/deployments/{queued['Id']}")
    page.locator(".gb-hero-meta .gb-pill", has_text="Waiting for checks").wait_for()
    banner = page.locator(".gb-checks-wait")
    banner.wait_for()
    assert "Now: build (queued)" in banner.inner_text(), banner.inner_text()

    repo.set_check_run(sha, "build", "in_progress")
    waiting_for(gitberth, app.id, one["Id"], "build (in progress)")
    until(lambda: "Now: build (in progress)" in banner.inner_text(), 30, "the page to say the check is in progress", seen=banner.inner_text)
    assert marker_of(url) == "checks v1"

    # It passed: the new version goes live. lint failed, but it isn't the check the app waits for.
    repo.set_check_run(sha, "build", "completed", "success")
    two = gitberth.wait_deploy(app.id, after=one["Id"], timeout=180)
    assert (two["CommitSha"], two["WaitingFor"]) == (sha, None), two
    until(lambda: marker_of(url) == "checks v2", 60, "the new version to answer", seen=lambda: get(url))
    log = gitberth.deploy_log(two["Id"])
    assert f"Waiting for the checks CI / build (push) on {sha[:7]} to pass before {app.name} goes live (up to 60 minutes)." in log, log
    assert "Checks passed: build" in log, log
    reads = repo.check_run_reads(since=since, sha=sha)
    assert reads, "Gitberth never read the commit's check runs"
    assert not gitberth.errors(page), gitberth.errors(page)


def test_a_push_whose_check_fails_never_goes_live(page, gitberth, github, apps, uniq):
    repo = github.create_repo(uniq("cf"), files={"marker.txt": "fails v1"})
    app = apps.track(gitberth.create_git_app(page, repo.url))
    one = gitberth.wait_deploy(app.id, timeout=420)
    url = gitberth.lan_url(app.id)
    until(lambda: marker_of(url) == "fails v1", 60, "the first version to answer", seen=lambda: get(url))
    first = repo.branch_sha("main")

    name = unique("ck-agent")
    token, _ = make_token(gitberth, page, name, "Admin")
    try:
        # The HTTP API: every check, as update_app_settings sets it; get_app says so.
        status, answer = api(gitberth, token, "update_app_settings", {"app": app.key, "wait_for_checks": "all", "checks_minutes": 30})
        assert status == 200, answer
        status, shown = api(gitberth, token, "get_app", {"app": app.key})
        assert status == 200, shown
        said = shown["git"]["wait_for_checks"]
        assert (said["checks"], said.get("names"), said["previews"], said["minutes"]) == ("all", None, False, 30), shown["git"]

        sha = repo.commit({"marker.txt": "fails v2"}, message="Break the tests")["sha"]
        repo.set_check_run(sha, "build", "in_progress")
        repo.set_foreign_status(sha, "ci/lint", "pending")
        waiting_for(gitberth, app.id, one["Id"], "ci/lint (pending)")
        assert marker_of(url) == "fails v1"

        # The build fails: the deploy ends Failed with why, and the old version keeps answering.
        repo.set_check_run(sha, "build", "completed", "failure")
        failed = gitberth.wait_deploy(app.id, after=one["Id"], statuses=("Failed",), timeout=180)
        assert (failed["CommitSha"], failed["Error"], failed["WaitingFor"]) == (sha, "CI didn't pass: build (failure)", None), failed
        assert "Failed: CI didn't pass: build (failure)" in gitberth.deploy_log(failed["Id"])
        row = gitberth.db.app(app.slug)
        assert row["CurrentCommit"] == first, row
        assert marker_of(url) == "fails v1"

        gitberth.open(page, f"/apps/{app.id}/deployments/{failed['Id']}")
        page.locator(".gb-banner", has_text="The deploy failed").wait_for()
        assert "CI didn't pass: build (failure)" in page.locator(".gb-banner", has_text="The deploy failed").inner_text()
        assert not gitberth.errors(page), gitberth.errors(page)
    finally:
        gitberth.open(page, "/settings#agents")
        row = page.locator("#agents").locator(".gb-token").filter(has=page.locator("strong", has_text=re.compile(f"^{re.escape(name)}$")))
        row.get_by_role("button", name=f"Revoke the token {name}").click()
        gitberth.confirm(page, "Revoke")
        gitberth.snackbar(page, re.escape(f"Token {name} is revoked."))


def test_a_gitlab_push_waits_for_the_statuses_its_ci_posts(page, gitberth, gitlab, gl_token, gl_on, apps, uniq, standins):
    ensure_token(gitberth, page, gl_token)
    project = gitlab.create_project(f"e2e/{uniq('glck')}", files={"marker.txt": "gitlab checks v1"})
    app = apps.track(gitberth.create_git_app(page, project.url))
    one = gitberth.wait_deploy(app.id, timeout=420)
    url = gitberth.lan_url(app.id)
    until(lambda: marker_of(url) == "gitlab checks v1", 60, "the first version to answer", seen=lambda: get(url))
    assert set_checks(gitberth, page, app, "all") == "Saved."

    # A push: built, then it waits. Gitberth's own status (and the pipeline GitLab makes for it) doesn't count, so the commit
    # has no check until its CI posts one.
    since = standins.seq()
    sha = project.commit({"marker.txt": "gitlab checks v2"}, message="Ship v2")["sha"]
    waiting_for(gitberth, app.id, one["Id"], "the commit has none yet")

    def post(state):
        status, _, body = gitlab.rest("POST", f"/projects/{project.id}/statuses/{sha}", token=gl_token, body={"state": state, "name": "test", "ref": "main"})
        assert status == 201, body

    post("running")
    waiting_for(gitberth, app.id, one["Id"], "test (running)")
    assert marker_of(url) == "gitlab checks v1"

    post("success")
    two = gitberth.wait_deploy(app.id, after=one["Id"], timeout=180)
    assert (two["CommitSha"], two["WaitingFor"]) == (sha, None), two
    until(lambda: marker_of(url) == "gitlab checks v2", 60, "the new version to answer", seen=lambda: get(url))
    assert "Checks passed: test" in gitberth.deploy_log(two["Id"])
    reads = gitlab.calls(since=since, path=r"/repository/commits/[0-9a-f]+/statuses", method="GET")
    assert reads, "Gitberth never read the commit's statuses"
    assert gitlab.calls(since=since, path=r"/pipelines", method="GET"), "Gitberth never read the commit's pipelines while it had no job"
