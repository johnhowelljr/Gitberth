"""Scenario 45: health alerts, the longer history and unhealthy restarts (src/Gitberth/Health/ResourceAlerts.cs,
HealthRules.cs, StatsStore.cs's roll-ups, ChartRange.cs; src/Gitberth/Keeper/UnhealthyRestarts.cs).

- Settings lists Health alerts right after Uptime and status page; Keep apps running has Restart apps that turn
  unhealthy, on; Notifications has An app's CPU or memory stays high and Gitberth restarts an unhealthy app, both on.
- A container of the scenario's own that keeps a CPU busy, limited to half of one (--cpus 0.5): with the rig's alert
  minute of a second (alertMinute=1), the default CPU above 90% for 10 minutes takes 10 s. The dashboard says so and its
  Activity has it; once it rests, the banner goes after 10 more and its Activity says it's back under.
- A container whose own health check a file makes fail (its restarts keep the file): Gitberth restarts it 3 times, then
  stops, says so on the dashboard and restarts it no more; the file gone, it's healthy and the banner goes.
- Hourly roll-ups seeded into stats.db show on the Health page's 7-day range, in its readings as a table.
- A chart reads out the reading under the pointer (its time and values), stays on it while new readings come in, and
  goes with the pointer; from the keyboard it reads out the newest, and the arrow keys, Home and End step through the
  readings (Esc puts it away). Gitberth's own container's CPU chart, on the Health page.
- Busiest first, a row that changes place is moved, not drawn anew: a container of the scenario's own that gets busy
  overtakes the one whose CPU chart is open and read out under the pointer (it stays read out), then rests and falls
  back while that chart has the keyboard's focus (it keeps the focus and the reading it was stepped to).

About 4 minutes: no app is built; four containers of the scenario's own, which go at its end with what it seeded.
"""
import secrets
import sqlite3
import time
from contextlib import closing
from datetime import datetime, timedelta, timezone
from types import SimpleNamespace

import pytest

from e2e import config
from e2e.engine import docker
from e2e.wait import until
from test_34_help import focus_on_title

ALPINE = "alpine:3.21"
# .NET's ticks, as stats.db keeps its times: 100 ns since 0001-01-01.
EPOCH_TICKS = 621_355_968_000_000_000


def flat(text):
    return " ".join((text or "").split())


def ticks(at):
    return EPOCH_TICKS + int(at.timestamp() * 10_000_000)


def stats_db():
    return closing(sqlite3.connect(f"{config.GBDATA}/stats.db", timeout=30, isolation_level=None))


def dashboard_says(gitberth, page, text):
    """Whether the dashboard's banners say it now (the page opened afresh)."""
    gitberth.open(page, "/")
    return text in flat(page.locator("main").inner_text())


def started_at(engine, name):
    return (engine.inspect(name) or {}).get("State", {}).get("StartedAt")


@pytest.fixture(scope="module")
def world(engine):
    tag = secrets.token_hex(2)
    w = SimpleNamespace(hot=f"gbe2e-hot-{tag}", sick=f"gbe2e-sick-{tag}")
    if not engine.image_exists(ALPINE):
        docker("pull", "-q", ALPINE, timeout=300)
    try:
        yield w
    finally:
        for c in (w.hot, w.sick):
            docker("rm", "-fv", c, check=False)
        try:
            with stats_db() as db:
                db.execute("DELETE FROM points_1h WHERE container = ?", (w.hot,))
        except sqlite3.Error as e:
            print(f"[e2e] couldn't take the seeded roll-ups out of stats.db after group 45: {e}")


def test_settings_have_health_alerts_and_the_new_switches(page, gitberth):
    gitberth.open(page, "/settings")
    links = page.locator(".gb-toc a")
    links.first.wait_for()
    names = [t.strip() for t in links.all_inner_texts()]
    # The sections are in alphabetical order.
    assert "Health alerts" in names and names == sorted(names, key=str.upper), names
    section = page.locator("section#health-alerts")
    assert section.get_by_role("switch", name="Alert on high CPU and memory").get_attribute("aria-checked") == "true"
    assert section.locator("#ha-cpu").input_value() == "90" and section.locator("#ha-cpu-min").input_value() == "10"
    assert section.locator("#ha-mem").input_value() == "90" and section.locator("#ha-mem-min").input_value() == "5"
    keep = page.locator("section#keep").get_by_role("switch", name="Restart apps that turn unhealthy", exact=True)
    assert keep.get_attribute("aria-checked") == "true"
    notifications = page.locator("#notifications")
    for name in ("An app's CPU or memory stays high", "Gitberth restarts an unhealthy app"):
        assert notifications.get_by_role("switch", name=name, exact=True).get_attribute("aria-checked") == "true", name


def test_a_busy_container_alerts_and_the_alert_ends_once_it_rests(page, gitberth, engine, world):
    # Busy while /tmp/hot is there; at rest without it.
    docker("run", "-d", "--name", world.hot, "--cpus", "0.5", "--init", ALPINE, "sh", "-c",
           "touch /tmp/hot; while :; do if [ -f /tmp/hot ]; then :; else sleep 1; fi; done")
    engine.wait_running(world.hot)
    banner = f"{world.hot}'s CPU is high"
    until(lambda: dashboard_says(gitberth, page, banner), 90, "the dashboard to say the CPU is high", interval=3)

    engine.exec(world.hot, "rm", "-f", "/tmp/hot")
    until(lambda: not dashboard_says(gitberth, page, banner), 90, "the banner to go once it rests", interval=3)
    gitberth.open(page, f"/apps/{world.hot}/activity")
    until(lambda: "It stayed under 90% of its 0.5-CPU limit for 10 minutes." in flat(page.locator("main").inner_text()), 30,
          "its Activity to say it's back under", seen=lambda: flat(page.locator("main").inner_text())[:600])
    assert "It used" in flat(page.locator("main").inner_text())


def test_an_unhealthy_container_is_restarted_three_times_then_left(page, gitberth, engine, world):
    docker("run", "-d", "--name", world.sick, "--init", "--stop-timeout", "2", "--health-cmd", "test ! -f /tmp/sick",
           "--health-interval", "2s", "--health-timeout", "2s", "--health-retries", "2", ALPINE, "sleep", "36000")
    until(lambda: "(healthy)" in docker("ps", "--filter", f"name={world.sick}", "--format", "{{.Status}}"), 60, "it to be healthy")
    starts = {started_at(engine, world.sick)}

    engine.exec(world.sick, "touch", "/tmp/sick")
    banner = f"{world.sick} stays unhealthy"

    def gave_up():
        starts.add(started_at(engine, world.sick))
        return dashboard_says(gitberth, page, banner)

    # Each restart waits for Docker as long as any change (a minute on a busy host): a generous wait, over as it gives up.
    until(gave_up, 300, "Gitberth to stop restarting it", interval=2, seen=lambda: len(starts))
    # Its first start and 3 restarts; none after it gave up.
    starts.add(started_at(engine, world.sick))
    assert len(starts) == 4, starts
    last = started_at(engine, world.sick)
    time.sleep(12)
    assert started_at(engine, world.sick) == last, "restarted again after Gitberth gave up"

    engine.exec(world.sick, "rm", "-f", "/tmp/sick")
    until(lambda: not dashboard_says(gitberth, page, banner), 120, "the banner to go once it's healthy", interval=3)
    gitberth.open(page, f"/apps/{world.sick}/activity")
    third = "Restarted by Gitberth: Docker said it was unhealthy (3 of at most 3 in an hour)."
    until(lambda: third in flat(page.locator("main").inner_text()), 60, "its Activity to say it was restarted 3 times",
          seen=lambda: flat(page.locator("main").inner_text())[:1500])


def test_the_7_day_range_shows_the_hourly_roll_ups(page, gitberth, engine, world):
    if not engine.running(world.hot):
        pytest.skip("needs the busy container from the scenario before")
    hour = datetime.now(timezone.utc).replace(minute=0, second=0, microsecond=0)
    rows = [(world.hot, ticks(hour - timedelta(hours=6 * i)), 42.0, 55.0, 64.0 * 2**20, 80.0 * 2**20, 1000.0, 2000.0) for i in range(1, 13)]
    with stats_db() as db:
        db.executemany("INSERT OR REPLACE INTO points_1h (container, t, cpu, cpu_max, mem, mem_max, rx, tx) VALUES (?, ?, ?, ?, ?, ?, ?, ?)", rows)

    gitberth.open(page, f"/health#hc-title-{world.hot}")
    page.get_by_role("radio", name="7 days").click()
    row = page.locator(".gb-hitem", has=page.locator(f"#hc-title-{world.hot}"))
    if row.locator(f"#hc-body-{world.hot}").count() == 0:
        row.get_by_role("button", name=f"Show {world.hot}'s charts").click()
    row.get_by_role("button", name="As a table").click()
    table = row.locator(".gb-mini-table").last
    until(lambda: sum(1 for t in table.locator("tbody tr").all_inner_texts() if "42%" in t) == 12, 30, "the 12 seeded hours in the table",
          seen=lambda: table.locator("tbody tr").all_inner_texts()[:4])
    assert "averaged over an hour" in table.locator("caption").inner_text()


def test_a_chart_reads_out_the_reading_under_the_pointer_and_steps_through_them_with_the_keys(page, gitberth):
    name = config.GITBERTH_CONTAINER
    gitberth.open(page, f"/health#hc-title-{name}")
    # The router puts the focus on the page's title once it's drawn: the chart is used after that.
    focus_on_title(page)
    # A to Z: the rows stay where they are, so the pointer stays on the chart (Busiest first moves them as their readings
    # change; the next test has a chart's row move while it's read out).
    page.locator(".gb-seg[aria-label='Order'] .gb-seg-btn", has_text="A to Z").click()
    row = page.locator(".gb-hitem", has=page.locator(f"#hc-title-{name}"))
    row.wait_for()
    if row.locator(f"#hc-body-{name}").count() == 0:
        row.locator(f"button[aria-controls='hc-body-{name}']").click()
    chart = row.locator(".gb-chart").first
    plot = chart.locator(".gb-chart-plot")
    until(lambda: plot.get_attribute("aria-valuenow") is not None and int(plot.get_attribute("aria-valuemax")) >= 2, 90,
          "the CPU chart to have a few readings", seen=lambda: plot.get_attribute("aria-valuetext"))
    hover = plot.locator(".gb-chart-hover")

    def shown():
        return hover.count() == 1 and hover.evaluate("e => e.style.visibility") == "visible"

    # The pointer: the newest reading, at the right edge, with its time and values.
    box = plot.bounding_box()
    page.mouse.move(box["x"] + box["width"] - 2, box["y"] + box["height"] / 2)
    until(shown, 10, "the reading under the pointer to be read out")
    when = hover.locator(".gb-tip-time").inner_text().strip()
    assert when and hover.locator(".gb-tip-row").count() >= 1, flat(hover.inner_text())
    # New readings come in (every 5 seconds) while it's open: it stays on the same one.
    newest = lambda: plot.evaluate("p => { const points = p.gbChart.points; return points[points.length - 1][0]; }")  # noqa: E731
    before = newest()
    until(lambda: newest() != before, 60, "a new reading to come in while the reading is read out")
    assert shown() and hover.locator(".gb-tip-time").inner_text().strip() == when, flat(hover.inner_text())
    page.mouse.move(2, 2)
    until(lambda: not shown(), 10, "the reading to go with the pointer")

    # The keyboard: Tab from the chart's title to the chart reads out the newest; the keys step through them.
    chart.locator(".gb-chart-title .gb-tipped").focus()
    page.keyboard.press("Tab")
    until(lambda: plot.evaluate("p => p === document.activeElement"), 10, "Tab to reach the chart")
    until(lambda: shown() and int(plot.get_attribute("aria-valuenow")) >= int(plot.get_attribute("aria-valuemax")) - 1, 10,
          "the newest reading to be read out as the chart takes the focus", seen=lambda: plot.get_attribute("aria-valuetext"))
    # Each key's step is read at once (the keys are handled as they're pressed); a reading that came in between moves the
    # chart under it, so a step is pressed again until it reads right.
    now = lambda: int(plot.get_attribute("aria-valuenow"))  # noqa: E731

    def stepped(keys, wanted):
        def press():
            for key in keys:
                page.keyboard.press(key)
            return now() == wanted() and shown()
        return press

    until(stepped(["End", "ArrowLeft"], lambda: int(plot.get_attribute("aria-valuemax")) - 1), 15, "the left arrow to step back one reading",
          seen=lambda: plot.get_attribute("aria-valuetext"))
    until(stepped(["Home"], lambda: 0), 15, "Home to go to the first reading", seen=lambda: plot.get_attribute("aria-valuetext"))
    until(stepped(["Home", "ArrowRight"], lambda: 1), 15, "the right arrow to step on", seen=lambda: plot.get_attribute("aria-valuetext"))
    until(stepped(["End"], lambda: int(plot.get_attribute("aria-valuemax"))), 15, "End to go to the newest",
          seen=lambda: plot.get_attribute("aria-valuetext"))
    # Every reading in turn, from the first: one by a mark (Gitberth recreated, a restart) also says what happened then.
    marks = plot.evaluate("p => { const c = p.gbChart, m = c.meta; return (c.marks || []).filter(k => k[0] > m.end - m.window && k[0] <= m.end).length; }")
    page.keyboard.press("Home")
    noted = 0
    for _ in range(int(plot.get_attribute("aria-valuemax")) + 1):
        noted += hover.locator(".gb-tip-note").count()
        page.keyboard.press("ArrowRight")
    print(f"[e2e] the chart's marks in its window: {marks}; readings that said what happened by one: {noted}")
    if marks:
        assert noted, f"{marks} mark(s) on the chart, and no reading said what happened by one"
    page.keyboard.press("Escape")
    until(lambda: not shown(), 10, "Esc to put the reading away")
    assert not gitberth.errors(page), gitberth.errors(page)


def test_a_charts_reading_and_focus_stay_when_its_row_changes_place(page, gitberth, engine):
    # Two containers of the test's own, at rest, found by what their names share: the list is theirs alone, by name.
    tag = secrets.token_hex(2)
    calm, load = f"gbe2e-ro{tag}-calm", f"gbe2e-ro{tag}-load"
    try:
        for c in (calm, load):
            docker("run", "-d", "--name", c, "--cpus", "0.5", "--init", ALPINE, "sleep", "36000")
            engine.wait_running(c)
        gitberth.open(page, "/health")
        assert page.locator(".gb-seg[aria-label='Order'] .gb-seg-btn[aria-checked='true']").inner_text().strip() == "Busiest first"
        page.locator("input[aria-label='Find a container']").fill(f"gbe2e-ro{tag}")

        def order():
            return [t.strip() for t in page.locator(".gb-hitem .gb-arow-title").all_inner_texts()]

        until(lambda: order() == [calm, load], 90, "both at rest, so by name", seen=order)
        row = page.locator(".gb-hitem", has=page.locator(f"#hc-title-{calm}"))
        row.locator(f"button[aria-controls='hc-body-{calm}']").click()
        chart = row.locator(".gb-chart").first
        plot = chart.locator(".gb-chart-plot")
        until(lambda: plot.get_attribute("aria-valuenow") is not None and int(plot.get_attribute("aria-valuemax")) >= 2, 90,
              "calm's CPU chart to have a few readings", seen=lambda: plot.get_attribute("aria-valuetext"))
        hover = plot.locator(".gb-chart-hover")

        def shown():
            return hover.count() == 1 and hover.evaluate("e => e.style.visibility") == "visible"

        def kept():
            # The chart and its reading layer are the ones the browser had: moved with the row, not drawn anew.
            return plot.evaluate("p => !!p.gbKept && !!p.querySelector('.gb-chart-hover')?.gbKept")

        # The pointer on the plot, near its foot: when the row moves down one place, it's still on the chart.
        box = plot.bounding_box()
        page.mouse.move(box["x"] + box["width"] - 2, box["y"] + box["height"] - 3)
        until(shown, 10, "the reading under the pointer to be read out")
        plot.evaluate("p => { p.gbKept = true; p.querySelector('.gb-chart-hover').gbKept = true; }")

        # load gets busy and overtakes calm: calm's row moves down one place, its reading still read out.
        docker("exec", "-d", load, "sh", "-c", "while [ ! -f /tmp/rest ]; do :; done")
        until(lambda: order() == [load, calm], 90, "load to overtake calm", seen=order)
        assert kept(), "calm's chart was drawn anew when its row moved"
        assert shown(), "the reading under the pointer went away when its row moved"

        # From the keyboard: Tab to the chart, a reading one step back; load rests and falls back below calm, whose row
        # moves up one place: the chart keeps the focus, and the reading it was stepped to.
        page.mouse.move(2, 2)
        until(lambda: not shown(), 10, "the reading to go with the pointer")
        chart.locator(".gb-chart-title .gb-tipped").focus()
        page.keyboard.press("Tab")
        until(lambda: plot.evaluate("p => p === document.activeElement"), 10, "Tab to reach the chart")

        def stepped_back():
            page.keyboard.press("End")
            page.keyboard.press("ArrowLeft")
            return int(plot.get_attribute("aria-valuenow")) == int(plot.get_attribute("aria-valuemax")) - 1 and shown()

        until(stepped_back, 15, "the left arrow to step back one reading", seen=lambda: plot.get_attribute("aria-valuetext"))
        when = hover.locator(".gb-tip-time").inner_text().strip()
        docker("exec", load, "touch", "/tmp/rest")
        until(lambda: order() == [calm, load], 90, "load to rest and fall back below calm", seen=order)
        assert kept(), "calm's chart was drawn anew when its row moved"
        assert plot.evaluate("p => p === document.activeElement"), "the chart lost the focus when its row moved"
        assert shown() and hover.locator(".gb-tip-time").inner_text().strip() == when, flat(hover.inner_text())
        page.keyboard.press("Escape")
        until(lambda: not shown(), 10, "Esc to put the reading away")
        assert not gitberth.errors(page), gitberth.errors(page)
    finally:
        docker("rm", "-fv", calm, load, check=False)
