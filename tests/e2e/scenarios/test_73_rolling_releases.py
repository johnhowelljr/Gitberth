"""Scenario 73: rolling releases (F2).

An app made from the edge test app (every answer says its release: X-Edge-Version), with a domain through Gitberth's
edge, set over the HTTP API (update_app_settings) to roll out: automatic, one stage of 50% for 9 minutes (a minute lasts
10 seconds in the rig: rolloutMinute).
- A push of release 2: once it passed its checks, its deploy is Rolling out and both versions answer through the edge in
  about the stage's share (visitors told apart by their browser, hashed, as they come without the edge's cookie); the
  edge's cookie keeps a visitor on one version (bucket 3 is the new one's, 97 the running one's) and a visitor without
  one gets it; the deploy's page shows the release. Once the stage's time is up everyone gets release 2, the deploy ends
  Succeeded with both versions' counts, and the temporary container is gone.
- A push of a release that answers 500: Rolling out again, the visits that reach it get 500, and it rolls itself back:
  everyone gets release 2 again, the deploy ends RolledBack with the numbers, and its container is gone.
- By hand, with Gitberth restarted in the middle of the release: both versions answer through the edge meanwhile, and
  once Gitberth is back the release goes on where it was; Advance over the HTTP API then sends everyone to it.

Left to the unit tests (RollingReleaseTests, RolloutPanelTests): the stages' rules and words, the timing with the clock
played, the rollback rule's thresholds, Roll back by hand, the edge's configuration and the counts.
"""
import json
import re
from types import SimpleNamespace

import pytest

from e2e import config
from e2e.edge import edge_config, wait_through_edge
from e2e.engine import docker
from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique, wait_deployed, wait_finished
from test_12_commit_statuses import add_domain, domains_turned_on
from test_29_mcp import make_token
from test_67_edge_analytics import api, low

STAGES = "50:9"


def version_of(visit):
    return (low(visit).get("x-edge-version") or "").strip()


def rolling_row(gitberth, app_id, sha):
    """The app's deploy of `sha` once it's rolling out (its release saved on its row), else None."""
    row = gitberth.db.one("SELECT * FROM Deployments WHERE AppId = ? AND CommitSha = ? ORDER BY Id DESC LIMIT 1", app_id, sha)
    return row if row is not None and row["Status"] == "RollingOut" and row["Rollout"] else None


def split_at_edge(app_id):
    """The edge's configuration splits the app's visitors (its rolling release's upstream map is there)."""
    try:
        return f"$gb_rup{app_id}" in edge_config()
    except Exception:  # noqa: BLE001 - the edge is reloading
        return False


@pytest.fixture(scope="module")
def world(gitberth, github, cloudflare, standins):
    zone = f"{unique('rr')}.test"
    cloudflare.zone(zone)
    with domains_turned_on(gitberth, gitberth.new_page, cloudflare):
        with own_apps(gitberth, standins, "rolling-releases") as (page, made):
            repo = github.create_repo(unique("rrapp"), template="edge")
            app = made.track(gitberth.create_git_app(page, repo.url))
            gitberth.wait_deploy(app.id, timeout=420)
            w = SimpleNamespace(page=page, repo=repo, app=app, host=f"app.{zone}", candidate=f"gb-{app.slug}_next")
            add_domain(gitberth, page, app, w.host)
            wait_through_edge(cloudflare, w.host)
            w.token, _ = make_token(gitberth, page, unique("rr"), "Admin")
            status, saved = api(gitberth, w.token, "update_app_settings", {"app": app.key, "rolling_releases": "automatic", "rollout_stages": STAGES})
            assert status == 200, saved
            status, shown = api(gitberth, w.token, "get_app", {"app": app.key})
            rolling = shown["git"]["rolling_releases"]
            assert status == 200 and (rolling["mode"], rolling["stages"], rolling["auto_rollback"], rolling.get("cant")) == ("automatic", STAGES, True, None), shown
            yield w


def visit(cloudflare, host, agent, cookie=None, path="/"):
    headers = {"User-Agent": agent, "Accept": "text/html"}
    if cookie is not None:
        headers["Cookie"] = cookie
    return cloudflare.visit(f"https://{host}{path}", headers=headers, client_ip="198.51.100.40")


def test_a_healthy_release_rolls_out_to_everyone(world, gitberth, cloudflare):
    w = world
    before = gitberth.db.last_deployment_id(w.app.id)
    sha = w.repo.commit({"version.txt": "2"}, message="Release 2")["sha"]
    dep = until(lambda: rolling_row(gitberth, w.app.id, sha), 420, "release 2's deploy to be rolling out", interval=2,
                seen=lambda: [{k: d[k] for k in ("Id", "Status", "CommitSha", "Error")} for d in gitberth.db.deployments(w.app.id)[:3]])
    until(lambda: split_at_edge(w.app.id), 60, "the edge to split the app's visitors", interval=1)
    cloudflare.wait_runs()

    # Visitors told apart by their browser: about half of them get the new version, the others the running one.
    versions = [version_of(visit(cloudflare, w.host, f"e2e-visitor-{n}")) for n in range(120)]
    new, old = versions.count("2"), versions.count("1")
    assert new + old == 120, versions
    assert 30 <= new <= 90, f"the new version got {new} of 120 visitors at a 50% stage"

    # The edge's cookie keeps a visitor where its bucket says, and one without it gets it.
    first = visit(cloudflare, w.host, "e2e-cookie-visitor")
    assert "gb_rollout=" in (low(first).get("set-cookie") or ""), low(first)
    assert {version_of(visit(cloudflare, w.host, f"e2e-any-{n}", cookie="gb_rollout=3")) for n in range(5)} == {"2"}
    assert {version_of(visit(cloudflare, w.host, f"e2e-any-{n}", cookie="gb_rollout=97")) for n in range(5)} == {"1"}
    # The same browser again without a cookie: the same version each time.
    assert len({version_of(visit(cloudflare, w.host, "e2e-same-browser")) for _ in range(6)}) == 1

    # The app's page says a release is under way, and its button opens the deploy's page, which shows it.
    gitberth.open(w.page, f"/apps/{w.app.key}")
    banner = w.page.locator(".gb-rollout-banner")
    banner.wait_for()
    assert f"A rolling release is under way: deploy #{dep['Id']}" in banner.inner_text(), banner.inner_text()
    banner.get_by_role("link", name="Open the deploy").click()
    w.page.wait_for_url(re.compile(rf"/apps/{w.app.id}/deployments/{dep['Id']}$"))
    panel = w.page.locator("#deploy-rollout")
    panel.wait_for()
    text = " ".join(panel.inner_text().split())
    assert "Rolling release" in text and "50% of visitors" in text and "Stage 1 of 1" in text, text
    assert w.page.locator("#deploy-rollout-advance").is_visible() and w.page.locator("#deploy-rollout-back").is_visible()

    # The stage's minute is up: everyone goes to release 2, and the temporary container goes.
    done = wait_deployed(gitberth, w.app.id, sha, after=before, timeout=240)
    rollout = json.loads(done["Rollout"])
    assert rollout["ended"] == "done" and rollout["counts"]["newRequests"] >= 30, rollout
    assert {version_of(visit(cloudflare, w.host, f"e2e-after-{n}")) for n in range(30)} == {"2"}
    until(lambda: not docker("container", "inspect", w.candidate, check=False).strip().startswith("[{"), 60, "the temporary container to go")
    until(lambda: "Everyone on the new version" in w.page.locator("#deploy-rollout").inner_text(), 30, "the deploy's page to say it ended",
          seen=lambda: w.page.locator("#deploy-rollout").inner_text())


def test_a_release_that_answers_500_rolls_itself_back(world, gitberth, cloudflare):
    w = world
    before = gitberth.db.last_deployment_id(w.app.id)
    sha = w.repo.commit({"version.txt": "3", "broken.txt": "this release answers 500"}, message="Release 3, broken")["sha"]
    until(lambda: rolling_row(gitberth, w.app.id, sha), 420, "release 3's deploy to be rolling out", interval=2,
          seen=lambda: [{k: d[k] for k in ("Id", "Status", "CommitSha", "Error")} for d in gitberth.db.deployments(w.app.id)[:3]])
    until(lambda: split_at_edge(w.app.id), 60, "the edge to split the app's visitors", interval=1)
    cloudflare.wait_runs()

    seen = {"500": 0, "sent": 0}

    def visitors_then_ended():
        # Each round's visitors: those on the new version get its 500s, which the edge counts for it.
        for n in range(20):
            seen["sent"] += 1
            r = visit(cloudflare, w.host, f"e2e-broken-{seen['sent']}")
            if r.get("status") == 500:
                seen["500"] += 1
        row = gitberth.db.one("SELECT * FROM Deployments WHERE AppId = ? AND CommitSha = ? ORDER BY Id DESC LIMIT 1", w.app.id, sha)
        return row if row["Status"] not in ("Queued", "Cloning", "Building", "Starting", "RollingOut") else None

    ended = until(visitors_then_ended, 180, "release 3 to roll itself back", interval=1,
                  seen=lambda: {"500s seen": seen["500"], "deploys": gitberth.db.deployments(w.app.id)[:2]})
    assert seen["500"] >= 5, seen
    assert ended["Status"] == "RolledBack", ended
    assert ended["Error"].startswith("Rolled back by itself"), ended["Error"]
    assert "server error" in ended["Error"] and "new version" in ended["Error"], ended["Error"]
    rollout = json.loads(ended["Rollout"])
    assert rollout["ended"] == "rolledBack" and rollout["counts"]["newErrors"] >= 5, rollout
    assert wait_finished(gitberth, w.app.id, sha, after=before)["Id"] == ended["Id"]
    # Everyone is on release 2 again, and release 3's container is gone.
    answers = [visit(cloudflare, w.host, f"e2e-back-{n}") for n in range(20)]
    assert {(a.get("status"), version_of(a)) for a in answers} == {(200, "2")}, [(a.get("status"), version_of(a)) for a in answers]
    until(lambda: not docker("container", "inspect", w.candidate, check=False).strip().startswith("[{"), 60, "release 3's container to go")


def test_a_release_by_hand_goes_on_after_gitberth_restarts(world, gitberth, cloudflare):
    w = world
    status, saved = api(gitberth, w.token, "update_app_settings", {"app": w.app.key, "rolling_releases": "by_hand", "rollout_stages": "50:1"})
    assert status == 200, saved
    before = gitberth.db.last_deployment_id(w.app.id)
    sha = w.repo.commit({"version.txt": "4", "broken.txt": None}, message="Release 4")["sha"]
    dep = until(lambda: rolling_row(gitberth, w.app.id, sha), 420, "release 4's deploy to be rolling out", interval=2,
                seen=lambda: [{k: d[k] for k in ("Id", "Status", "CommitSha", "Error")} for d in gitberth.db.deployments(w.app.id)[:3]])
    until(lambda: split_at_edge(w.app.id), 60, "the edge to split the app's visitors", interval=1)

    # Gitberth restarts in the middle of it: both versions keep answering through the edge meanwhile, and once it's back
    # the release goes on where it was (by hand: it still waits for Advance).
    docker("restart", "-t", "30", config.GITBERTH_CONTAINER, timeout=180)
    assert {visit(cloudflare, w.host, f"e2e-during-{n}").get("status") for n in range(10)} == {200}
    gitberth.wait_up()
    until(lambda: "Gitberth restarted during the rolling release: it goes on where it was." in gitberth.deploy_log(dep["Id"])
          and rolling_row(gitberth, w.app.id, sha) is not None, 120, "the release to go on after the restart", interval=2,
          seen=lambda: gitberth.deploy_log(dep["Id"], tail=8))
    versions = {version_of(visit(cloudflare, w.host, f"e2e-resumed-{n}")) for n in range(40)}
    assert versions == {"2", "4"}, versions

    # Advance (over the HTTP API): after its only stage, everyone goes to release 4.
    status, advanced = api(gitberth, w.token, "advance_rollout", {"app": w.app.key})
    assert status == 200 and advanced["deployment_id"] == dep["Id"], advanced
    done = wait_deployed(gitberth, w.app.id, sha, after=before, timeout=180)
    assert json.loads(done["Rollout"])["ended"] == "done", done["Rollout"]
    assert {version_of(visit(cloudflare, w.host, f"e2e-four-{n}")) for n in range(20)} == {"4"}
    until(lambda: not docker("container", "inspect", w.candidate, check=False).strip().startswith("[{"), 60, "the temporary container to go")
