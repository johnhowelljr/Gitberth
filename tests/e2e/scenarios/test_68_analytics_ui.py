"""Scenario 68: the Analytics tab, Vercel's analytics calls at the edge, and the alert after a deploy (C2).

- Scenario 67's app with a domain, through Gitberth's edge. Visits made here show on its Analytics tab: the tiles, the
  charts and the top pages; the period switch puts 7 days in the page's address. Its Overview has the last hour.
- The edge answers Vercel's analytics addresses for the app: /_vercel/insights/script.js is Gitberth's own script, and a
  view posted to /_vercel/insights/view counts as a page view of the page it names.
- A deploy that starts answering 500 (a commit that sets EDGE_FAIL=/ in its Dockerfile) raises the alert: a webhook
  destination gets deploy.errors-jumped, get_app_analytics has it, and the app's page shows the banner. Its Roll back
  goes back to the deploy before, which answers again, and the banner goes. The rig's alert minute is 6 s
  (GITBERTH_TEST_TIMINGS deployAlertMinute=6): the window is the one whole minute of counts after the deploy.

Left to the unit tests (AnalyticsTabTests): the alert's thresholds, every empty state, the lists' Other, the words, the
edge's configuration for sites and uncounted apps, and the posted views' parsing.
"""
import json
import re
import time
from datetime import datetime, timezone
from types import SimpleNamespace

import pytest

from e2e import config
from e2e.standin import Notify
from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique
from test_12_commit_statuses import add_domain, domains_turned_on
from test_21_notifications import add_destination, remove_all
from test_29_mcp import make_token
from test_67_edge_analytics import api, every_path_rule, through_edge, visit

TAB = "#gb-analytics"
BANNER = ".gb-errors-alert"

# The app's Dockerfile as the commit that breaks it has it: its home page answers 500.
BROKEN = """FROM python:3.12-alpine
WORKDIR /app
COPY server.py .
ENV EDGE_FAIL=/
EXPOSE 8080
CMD ["python3", "-u", "/app/server.py"]
"""


def flat(text):
    return " ".join((text or "").split())


def said(page):
    """What the page shows now, for a failure's message: its address, its snackbars and its banners."""
    return {"url": page.url, "snackbars": [flat(t) for t in page.locator(".mud-snackbar").all_inner_texts()],
            "banners": [flat(t) for t in page.locator(".gb-banner").all_inner_texts()]}


def alert_window(engine):
    """The alert's window and how long after it the alert comes, in seconds, as the rig runs it (its test timings'
    deployAlertMinute: 6 s, so the one whole minute of counts after the deploy), else as an install does (10 minutes)."""
    timings = engine.env(config.GITBERTH_CONTAINER).get("GITBERTH_TEST_TIMINGS") or ""
    found = re.search(r"(?:^|,)\s*deployAlertMinute=([0-9.]+)", timings)
    minute = float(found.group(1)) if found else 60.0
    window = max(60, -(-int(minute * 10 * 1000) // 60_000) * 60)
    return window, max(minute, 10.0) + minute


def utc_seconds(text):
    """A time as Gitberth's database keeps it (2026-12-21 05:59:00.1234567, UTC) in unix seconds."""
    t = str(text).replace(" ", "T").rstrip("Z")
    if "." in t:
        head, frac = t.split(".", 1)
        t = f"{head}.{''.join(c for c in frac if c.isdigit())[:6]}"
    return datetime.fromisoformat(t).replace(tzinfo=timezone.utc).timestamp()


@pytest.fixture(scope="module")
def world(gitberth, github, cloudflare, standins):
    zone = f"{unique('an')}.test"
    cloudflare.zone(zone)
    with domains_turned_on(gitberth, gitberth.new_page, cloudflare):
        with own_apps(gitberth, standins, "analytics-ui") as (page, made):
            repo = github.create_repo(unique("anapp"), template="edge")
            app = made.track(gitberth.create_git_app(page, repo.url))
            gitberth.wait_deploy(app.id, timeout=420)
            w = SimpleNamespace(page=page, repo=repo, app=app, host=f"app.{zone}")
            add_domain(gitberth, page, app, w.host)
            until(lambda: through_edge(cloudflare, w.host), 120, "the domain's route to move onto Gitberth's edge", interval=2,
                  seen=lambda: every_path_rule(cloudflare, w.host))
            cloudflare.wait_runs()
            w.token, _ = make_token(gitberth, page, unique("an"), "Admin")
            yield w


def test_visits_show_on_the_analytics_tab_and_the_period_goes_in_the_address(world, gitberth, cloudflare):
    w = world
    base = f"https://{w.host}"
    until(lambda: visit(cloudflare, base + "/").get("status") == 200, 60, "the app's domain to answer through the edge", interval=1)
    for path in ("/", "/about", "/about"):
        assert visit(cloudflare, base + path, client_ip="203.0.113.41")["status"] == 200
    gitberth.open(w.page, f"/apps/{w.app.key}/analytics")
    tab = w.page.locator(TAB)

    def tiles():
        text = flat(tab.inner_text())
        return text if "Page views" in text and "/about" in text and "Requests by status" in text else None

    until(tiles, 90, "the visits to show on the Analytics tab", interval=2, seen=lambda: flat(tab.inner_text()))
    tile = flat(w.page.locator(".gb-an-tile", has_text="Page views").inner_text())
    assert int(tile.split()[2].replace(",", "")) >= 3, tile
    assert "Visitors and page views" in flat(tab.inner_text())
    # The period: 7 days, in the page's address.
    errors = []
    w.page.on("console", lambda m: errors.append(m.text) if m.type == "error" else None)
    w.page.on("pageerror", lambda e: errors.append(str(e)))
    tab.get_by_role("radio", name="7 days").click()
    # Playwright follows the page's address only while it's asked something: wait_for_url, not a poll of page.url.
    try:
        w.page.wait_for_url(re.compile(r"/analytics\?range=7d$"), timeout=15_000)
    except Exception:  # noqa: BLE001
        raise AssertionError(f"the period didn't go in the address: {said(w.page)} {errors}") from None
    until(lambda: w.page.get_by_role("radio", name="7 days").get_attribute("aria-checked") == "true", 15, "7 days to be picked")
    until(lambda: "vs the 7 days before" in flat(tab.inner_text()) or "Nothing the 7 days before" in flat(tab.inner_text()), 30,
          "the tiles to compare with the 7 days before", seen=lambda: flat(tab.inner_text()))
    # The Overview's last hour.
    gitberth.open(w.page, f"/apps/{w.app.key}")
    hour = w.page.locator("#gb-traffic-hour")
    until(lambda: "requests" in flat(hour.inner_text()), 30, "the Overview's last hour", seen=lambda: flat(hour.inner_text()))


def test_the_edge_answers_vercels_analytics_calls_and_a_posted_view_counts(world, gitberth, cloudflare):
    w = world
    base = f"https://{w.host}"
    script = visit(cloudflare, base + "/_vercel/insights/script.js")
    assert script["status"] == 200, script
    headers = {k.lower(): v for k, v in (script.get("headers") or {}).items()}
    assert headers.get("content-type", "").startswith("application/javascript"), headers
    assert "vaq" in script["body"] and "/_vercel/insights" in script["body"], script["body"][:300]
    assert visit(cloudflare, base + "/_vercel/speed-insights/script.js")["status"] == 200
    assert visit(cloudflare, base + "/_vercel/speed-insights/vitals", method="POST", body="{}",
                 headers={"Content-Type": "application/json"})["status"] == 204
    body = json.dumps({"o": f"{base}/spa/checkout?step=2", "r": f"{base}/", "ts": int(time.time() * 1000)})
    posted = visit(cloudflare, base + "/_vercel/insights/view", method="POST", body=body, headers={"Content-Type": "application/json"},
                   client_ip="203.0.113.42")
    assert posted["status"] == 204, posted

    def counted():
        status, report = api(gitberth, w.token, "get_app_analytics", {"app": w.app.key, "range": "24h", "top": 50})
        assert status == 200, report
        return report if any(p["name"] == "/spa/checkout" for p in report["top_pages"]) else None

    report = until(counted, 60, "the posted view to count as a page view", interval=3,
                   seen=lambda: api(gitberth, w.token, "get_app_analytics", {"app": w.app.key, "range": "24h", "top": 50})[1])
    # It's a page view, never one of the app's requests: no path of Vercel's is among them.
    assert not any("_vercel" in p["name"] for p in report["top_pages"]), report["top_pages"]


def test_a_deploy_that_starts_failing_raises_the_alert_and_its_roll_back_answers_again(world, gitberth, cloudflare, standins, engine):
    w = world
    window, after = alert_window(engine)
    notify = Notify(standins)
    page = gitberth.new_page()
    mark = standins.seq()
    add_destination(gitberth, page, "Webhook", {"Name": "Alerts", "URL": Notify.WEBHOOK})
    try:
        before = gitberth.db.deployments(w.app.id)[0]["Id"]
        w.repo.commit({"Dockerfile": BROKEN}, message="Break the home page")
        bad = gitberth.wait_deploy(w.app.id, after=before, timeout=420)
        base = f"https://{w.host}"
        # Visits through the whole minutes after the one the deploy finished in: the window the alert is judged on.
        end = (int(utc_seconds(bad["FinishedAt"])) // 60 + 1) * 60 + window + 3
        sent, failed = 0, 0
        while time.time() < end:
            sent += 1
            failed += visit(cloudflare, base + "/", client_ip=f"198.51.100.{sent % 200}").get("status") == 500
            time.sleep(0.2 if window <= 60 else 0.5)
        assert failed >= 20, (sent, failed)

        def alerted():
            status, report = api(gitberth, w.token, "get_app_analytics", {"app": w.app.key, "range": "1h"})
            assert status == 200, report
            alert = report.get("errors_after_deploy")
            return alert if alert and alert["deployment_id"] == bad["Id"] else None

        alert = until(alerted, after + 75, "the alert after the deploy", interval=3,
                      seen=lambda: api(gitberth, w.token, "get_app_analytics", {"app": w.app.key, "range": "1h"})[1].get("errors_after_deploy"))
        assert alert["server_errors"] >= 5 and alert["error_rate"] >= 0.05, alert
        told = notify.wait(mark, "notify.e2e.test", check=lambda calls: any(c["headers"].get("X-Gitberth-Event") == "deploy.errors-jumped" for c in calls),
                           what="the alert's notification")
        hook = next(c for c in told if c["headers"].get("X-Gitberth-Event") == "deploy.errors-jumped")["body"]
        assert hook["deployment"] == bad["Id"] and hook["level"] == "critical", hook
        assert "errors jumped after its deploy" in hook["title"], hook

        # The banner, and its Roll back to the deploy before.
        gitberth.open(w.page, f"/apps/{w.app.key}")
        banner = w.page.locator(BANNER)
        banner.wait_for(timeout=60_000)
        assert f"Errors jumped after deploy #{bad['Id']}" in flat(banner.inner_text()), flat(banner.inner_text())
        assert "Roll back goes to deploy #" in flat(banner.inner_text()), flat(banner.inner_text())
        banner.get_by_role("button", name="Roll back", exact=True).click()
        dialog = w.page.locator(".mud-dialog")
        dialog.wait_for()
        assert "Roll back to #" in flat(dialog.inner_text()), flat(dialog.inner_text())
        gitberth.confirm(w.page, "Roll back")
        try:
            w.page.wait_for_url(re.compile(r"/deployments/\d+$"), timeout=60_000)
        except Exception:  # noqa: BLE001
            raise AssertionError(f"the rollback's page didn't open: {said(w.page)}") from None
        rolled = gitberth.wait_deploy(w.app.id, after=bad["Id"], timeout=300)
        assert rolled["Trigger"] == "Rollback", rolled
        until(lambda: visit(cloudflare, base + "/").get("status") == 200, 60, "the app to answer again after the rollback", interval=1)
        gitberth.open(w.page, f"/apps/{w.app.key}")
        w.page.locator("button[aria-label='More actions']").wait_for()
        until(lambda: w.page.locator(BANNER).count() == 0, 30, "the banner to go once the rollback succeeded")
    finally:
        page.close()
        remove_all(gitberth)
