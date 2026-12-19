"""Scenario 49: logs that last.

- An uploaded app (nginx, which logs each request to stdout) is asked for /?first-…, deployed again and asked for
  /?second-…, then restarted (docker restart: the same container) and asked for /?third-…. Its Logs tab's History
  shows all three lines, oldest first, a marker at each deploy ("Deploy #N started this version") and one where the
  container started again; its search finds a "quoted phrase" and marks it; Download has every line as text.
- A container started by hand (not an app Gitberth made) writes lines too: Settings › Logs sends them to a real Grafana
  Loki in the rig (added through its dialog, with its test line), to a syslog listener over UDP and over TCP, and to an
  HTTP listener for that one container only (Chosen apps). Each one gets the lines, in its own format.
- Retention: lines older than the days kept go as soon as Settings › Logs is saved.
"""
import json
import re
import socket
import sqlite3
import threading
import time
from contextlib import closing
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, quote, urlsplit

from e2e import config
from e2e.engine import docker
from e2e.gitberth import App
from e2e.net import get
from e2e.wait import until
from test_29_mcp import make_token
from test_46_uploads import flat, upload_api, zip_bytes

LOGS_DB = f"{config.GBDATA}/logs.db"
LOKI = "gbe2e-loki"
LOKI_IMAGE = "grafana/loki:3.4.2"
# The runner itself listens for syslog and HTTP: Gitberth reaches it by its name on the rig's network.
RUNNER = "gbe2e-runner"
SYSLOG_PORT = 5514
HTTP_PORT = 8098

DOCKERFILE = """FROM nginx:alpine
COPY index.html /usr/share/nginx/html/index.html
EXPOSE 80
"""


def site(name, version):
    return zip_bytes([(f"{name}/Dockerfile", DOCKERFILE), (f"{name}/index.html", f"<!doctype html><title>{name}</title><h1>{name} {version}</h1>")])


def ticks(dt):
    """A time as .NET ticks (what logs.db keeps)."""
    return 621355968000000000 + int((dt - datetime(1970, 1, 1, tzinfo=timezone.utc)).total_seconds() * 10_000_000)


def store(sql, *params):
    """logs.db, as Gitberth keeps it (the runner has Gitberth's data volume)."""
    with closing(sqlite3.connect(LOGS_DB, timeout=15)) as c:
        rows = c.execute(sql, params).fetchall()
        c.commit()
        return rows


def kept(key, text):
    """The kept lines of a source key with this text in them."""
    return [r[0] for r in store("SELECT l.text FROM lines l JOIN units u ON u.id = l.unit WHERE u.key = ? AND l.text LIKE ? ORDER BY l.t",
                                key, f"%{text}%")]


def history(page):
    return page.locator("#lh-lines")


def test_an_apps_history_lasts_through_a_redeploy_and_a_restart_with_markers_search_and_download(page, gitberth, apps, uniq):
    name = uniq("lg")
    tag = uniq("t")
    token, _ = make_token(gitberth, page, uniq("lgt"), "Admin")

    # ---- v1, asked for /?first-…: nginx writes the request to stdout.
    status, answer = upload_api(gitberth, token, name, f"{name}.zip", site(name, "v1"), wait=True)
    assert status == 200 and answer["deploy"]["status"] == "Succeeded", (status, answer)
    app = apps.track(App(answer["id"], gitberth.db.app_by_id(answer["id"])["Slug"], name))
    url = gitberth.lan_url(app.id)
    key = f"app:{app.slug}"
    until(lambda: f"{name} v1" in get(url + "/")[1], 60, f"{url} to serve v1")
    get(f"{url}/?first-{tag}")
    until(lambda: kept(key, f"first-{tag}"), 30, "the first request's line in logs.db", seen=lambda: kept(key, ""))

    # ---- v2, a new container: the history goes on, with a marker for its deploy.
    status, answer = upload_api(gitberth, token, app.key, "v2.zip", site(name, "v2"), wait=True)
    assert status == 200 and answer["deploy"]["status"] == "Succeeded", (status, answer)
    until(lambda: f"{name} v2" in get(url + "/")[1], 60, f"{url} to serve v2")
    get(f"{url}/?second-{tag}")
    until(lambda: kept(key, f"second-{tag}"), 30, "the second request's line in logs.db", seen=lambda: kept(key, ""))

    # ---- The same container stopped and started: a marker, and the history goes on again.
    docker("restart", app.container)
    until(lambda: get(url + "/")[0] == 200, 60, f"{url} to answer after the restart")
    get(f"{url}/?third-{tag}")
    until(lambda: kept(key, f"third-{tag}"), 30, "the third request's line in logs.db", seen=lambda: kept(key, ""))

    # ---- The Logs tab's History: every line, oldest first, with the markers between them.
    gitberth.open(page, f"/apps/{app.key}/logs")
    page.locator("#logs-mode .gb-seg-btn", has_text="History").click()
    lines = history(page)
    until(lambda: f"third-{tag}" in lines.inner_text(), 30, "the History to show the third line", seen=lines.inner_text)
    text = lines.inner_text()
    order = [text.index(f"{w}-{tag}") for w in ("first", "second", "third")]
    assert order == sorted(order), text[-3000:]
    deploys = page.locator("#lh-lines .gb-lh-mark[data-mark='deploy'] .gb-ln-text").all_inner_texts()
    assert len(deploys) >= 2, text[-3000:]
    assert all(re.match(r"Deploy #\d+ started this version", flat(t)) for t in deploys), deploys
    restarted = page.locator("#lh-lines .gb-lh-mark", has_text="The container started again.")
    assert restarted.count() >= 1, text[-3000:]
    # The restart's marker sits between the second and the third line.
    assert text.index(f"second-{tag}") < text.rindex("The container started again.") < text.index(f"third-{tag}"), text[-3000:]

    # ---- Search: a quoted phrase finds that line only, and marks the words.
    search = page.locator("#lh-search")
    search.fill(f'"GET /?second-{tag}"')
    search.press("Enter")
    until(lambda: f"second-{tag}" in lines.inner_text() and f"first-{tag}" not in lines.inner_text(), 30, "the search to find the second line only",
          seen=lines.inner_text)
    assert f"third-{tag}" not in lines.inner_text()
    hits = page.locator("#lh-lines mark.gb-lh-hit").all_inner_texts()
    assert any(f"second-{tag}" in h for h in hits), hits
    # stderr alone: nginx's requests are on stdout, so the search finds nothing there.
    page.locator(".gb-seg[aria-label='Streams'] .gb-seg-btn", has_text="stderr").click()
    until(lambda: "No kept line in this range has those words." in lines.inner_text(), 30, "stderr to have no such line", seen=lines.inner_text)

    # ---- Download: every line of the range as text, the markers too, oldest first. It's the page's own: its address
    # follows the filters and carries a one-time ticket the page gives (ExportTickets), which the sign-in's cookie alone
    # never gets; the same address again is refused.
    search.fill("")
    search.press("Enter")
    page.locator(".gb-seg[aria-label='Streams'] .gb-seg-btn", has_text="Both").click()
    until(lambda: f"first-{tag}" in lines.inner_text(), 30, "the History to show every line again", seen=lines.inner_text)
    with page.expect_download(timeout=60_000) as download:
        page.locator('#logs-history button[data-tip="logs.download"]').click()
    assert download.value.failure() is None, download.value.failure()
    asked = parse_qs(urlsplit(download.value.url).query)
    assert "stream" not in asked and "q" not in asked and len(asked.get("ticket", [])) == 1, download.value.url
    with open(download.value.path(), encoding="utf-8") as f:
        body = f.read()
    again = page.request.get(download.value.url)
    assert again.status == 403 and "for one use" in again.text(), (again.status, again.text()[:300])
    got = [body.index(f"{w}-{tag}") for w in ("first", "second", "third")]
    assert got == sorted(got), body[-2000:]
    assert re.search(r"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z stdout .*GET /\?first-", body, re.M), body[:2000]
    assert re.search(r"^\d{4}-\d\d-\d\dT[^ ]+ gitberth Deploy #\d+ started this version", body, re.M), body[:2000]
    assert not gitberth.errors(page), gitberth.errors(page)


# ---- listeners in the runner: syslog (UDP and TCP, octet counting) and HTTP ----

class Syslog:
    def __init__(self):
        self.lock = threading.Lock()
        self.messages = []  # (transport, message)
        self.udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.udp.bind(("0.0.0.0", SYSLOG_PORT))
        self.tcp = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.tcp.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.tcp.bind(("0.0.0.0", SYSLOG_PORT))
        self.tcp.listen(8)
        self.open = True
        threading.Thread(target=self._udp, daemon=True).start()
        threading.Thread(target=self._accept, daemon=True).start()

    def _add(self, transport, message):
        with self.lock:
            self.messages.append((transport, message))

    def _udp(self):
        while self.open:
            try:
                data, _ = self.udp.recvfrom(65535)
            except OSError:
                return
            self._add("udp", data.decode("utf-8", "replace"))

    def _accept(self):
        while self.open:
            try:
                conn, _ = self.tcp.accept()
            except OSError:
                return
            threading.Thread(target=self._read, args=(conn,), daemon=True).start()

    def _read(self, conn):
        buffer = b""
        with conn:
            while self.open:
                try:
                    chunk = conn.recv(65536)
                except OSError:
                    return
                if not chunk:
                    return
                buffer += chunk
                # Octet counting: "<length> <message>", one after the other.
                while b" " in buffer:
                    length, rest = buffer.split(b" ", 1)
                    if not length.isdigit() or len(rest) < int(length):
                        break
                    n = int(length)
                    self._add("tcp", rest[:n].decode("utf-8", "replace"))
                    buffer = rest[n:]

    def having(self, transport, text):
        with self.lock:
            return [m for t, m in self.messages if t == transport and text in m]

    def close(self):
        self.open = False
        for s in (self.udp, self.tcp):
            try:
                s.close()
            except OSError:
                pass


class Http:
    def __init__(self):
        self.lock = threading.Lock()
        self.batches = []  # (headers, JSON body)
        outer = self

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):  # noqa: N802 - http.server's name
                body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
                with outer.lock:
                    outer.batches.append((dict(self.headers), json.loads(body or b"[]")))
                self.send_response(204)
                self.end_headers()

            def log_message(self, *args):
                pass

        self.server = ThreadingHTTPServer(("0.0.0.0", HTTP_PORT), Handler)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def lines(self):
        with self.lock:
            return [line for _, batch in self.batches for line in batch]

    def close(self):
        self.server.shutdown()
        self.server.server_close()


def loki_lines(query, since):
    status, text = get(f"http://{LOKI}:3100/loki/api/v1/query_range?query={quote(query)}&start={int(since * 1e9)}&limit=500&direction=forward")
    if status != 200:
        return []
    return [(s["stream"], v[1]) for s in json.loads(text)["data"]["result"] for v in s["values"]]


def add_destination(gitberth, page, kind, fields, apps=None):
    """Settings › Logs › Add a destination, its dialog filled in as someone does it, then Add and send a test. The dialog
    opens and closes over the page's connection, which a busy host has held up for more than 30 s: each is waited for up
    to two minutes (it returns as soon as it's done)."""
    section = page.locator("#logs")
    section.get_by_role("button", name="Add a destination").click()
    dialog = page.get_by_role("dialog")
    dialog.wait_for(timeout=120_000)
    dialog.locator(".gb-seg[aria-label='Kind of destination'] .gb-seg-btn", has_text=kind).click()
    for selector, value in fields.items():
        if selector.startswith("seg:"):
            label, text = selector[4:], value
            dialog.locator(f".gb-seg[aria-label='{label}'] .gb-seg-btn", has_text=text).click()
        else:
            dialog.locator(selector).fill(value)
    if apps:
        dialog.locator(".gb-seg[aria-label=\"Which apps' logs\"] .gb-seg-btn", has_text="Chosen apps").click()
        for title in apps:
            dialog.locator(".gb-drain-apps label", has_text=title).locator("input").check()
    dialog.get_by_role("button", name="Add and send a test").click()
    dialog.wait_for(state="detached", timeout=120_000)
    return flat(gitberth.snackbar(page, r"^Added ", timeout=120_000))


def remove_destinations(gitberth, page):
    gitberth.open(page, "/settings#logs")
    section = page.locator("#logs")
    section.wait_for()
    while section.locator(".gb-notirow").count() > 0:
        before = section.locator(".gb-notirow").count()
        section.locator(".gb-notirow").first.get_by_role("button", name=re.compile("^Remove ")).click()
        gitberth.confirm(page, "Stop sending")
        until(lambda: section.locator(".gb-notirow").count() < before, 15, "the destination to go")


def test_logs_go_to_loki_syslog_and_a_url_and_old_lines_go_when_settings_logs_is_saved(page, gitberth, uniq):
    tag = uniq("d")
    chatty = f"lg-hand-{tag}"
    docker("rm", "-fv", LOKI, chatty, check=False)
    docker("run", "-d", "--name", LOKI, "--network", "gbe2e", LOKI_IMAGE, "-config.file=/etc/loki/local-config.yaml")
    syslog, http = Syslog(), Http()
    since = time.time() - 5
    try:
        until(lambda: get(f"http://{LOKI}:3100/ready")[0] == 200, 120, "Loki to be ready", interval=2, seen=lambda: get(f"http://{LOKI}:3100/ready"))
        # A container made by hand: not an app Gitberth made, kept by its name.
        docker("run", "-d", "--name", chatty, "busybox:1.36", "sh", "-c", f"i=0; while true; do echo drain-{tag} $i; i=$((i+1)); sleep 0.5; done")
        until(lambda: kept(f"ctr:{chatty}", f"drain-{tag}"), 60, "the hand-made container's lines in logs.db", seen=lambda: kept(f"ctr:{chatty}", ""))

        gitberth.open(page, "/settings#logs")
        page.locator("#logs").wait_for()
        said = add_destination(gitberth, page, "Loki", {"#dr-name": "Grafana", "#dr-url": f"http://{LOKI}:3100"})
        assert said == "Added Grafana: a test line went there, and every new line goes there too.", said
        add_destination(gitberth, page, "Syslog", {"#dr-name": "NAS udp", "#dr-host": RUNNER, "#dr-port": str(SYSLOG_PORT)})
        add_destination(gitberth, page, "Syslog", {"#dr-name": "NAS tcp", "#dr-host": RUNNER, "#dr-port": str(SYSLOG_PORT), "seg:How messages travel": "TCP"})
        add_destination(gitberth, page, "HTTP", {"#dr-name": "Collector", "#dr-url": f"http://{RUNNER}:{HTTP_PORT}/logs"}, apps=[chatty])
        rows = page.locator("#logs .gb-notirow")
        assert rows.count() == 4
        assert "Loki · http://gbe2e-loki:3100/loki/api/v1/push · Every app" in flat(rows.nth(0).inner_text()), flat(rows.nth(0).inner_text())
        assert f"HTTP · http://{RUNNER}:{HTTP_PORT}/logs · {chatty}" in flat(rows.nth(3).inner_text()), flat(rows.nth(3).inner_text())

        # Loki: the test line, then the container's lines with its labels.
        until(lambda: loki_lines('{app="gitberth"} |= "Gitberth can reach this destination"', since), 60, "Loki to have the test line")
        found = until(lambda: loki_lines(f'{{container="{chatty}"}}', since), 60, "Loki to have the container's lines")
        stream, line = found[-1]
        assert (stream["app"], stream["container"], stream["stream"]) == (chatty, chatty, "stdout"), stream
        assert line.startswith(f"drain-{tag} "), line

        # Syslog over UDP and TCP: RFC 5424, daemon.info, the container as APP-NAME and PROCID.
        pattern = re.compile(rf"^<30>1 \d{{4}}-\d\d-\d\dT[\d:.]+Z \S+ {re.escape(chatty)} {re.escape(chatty)} stdout - drain-{tag} \d+$")
        for transport in ("udp", "tcp"):
            got = until(lambda: syslog.having(transport, f"drain-{tag}"), 60, f"syslog over {transport} to have the container's lines",
                        seen=lambda: syslog.messages[-5:])
            assert pattern.match(got[-1]), got[-1]

        # HTTP: JSON batches with only the chosen container's lines.
        until(lambda: any(f"drain-{tag}" in (x.get("line") or "") for x in http.lines()), 60, "the HTTP listener to have the container's lines",
              seen=lambda: http.lines()[-3:])
        assert {x["container"] for x in http.lines() if x.get("app") != "gitberth"} == {chatty}, {x["container"] for x in http.lines()}
        sample = next(x for x in http.lines() if f"drain-{tag}" in (x.get("line") or ""))
        assert (sample["app"], sample["stream"]) == (chatty, "stdout") and re.fullmatch(r"\d{4}-\d\d-\d\dT[\d:.]+Z", sample["time"]), sample

        # Each row says how it's doing.
        until(lambda: all("Sent " in flat(rows.nth(i).inner_text()) for i in range(4)), 30, "every destination's row to say it sent lines",
              seen=lambda: [flat(rows.nth(i).inner_text()) for i in range(4)])

        # ---- Retention: three lines of 30 days ago go when Settings › Logs is saved.
        unit = store("SELECT id FROM units WHERE key = ?", f"ctr:{chatty}")[0][0]
        old = ticks(datetime.now(timezone.utc) - timedelta(days=30))
        lowest = store("SELECT MIN(id) FROM lines")[0][0]
        for i in range(3):
            store("INSERT INTO lines (id, unit, t, stream, text) VALUES (?, ?, ?, 1, ?)", lowest - 3 + i, unit, old + i, f"ancient-{tag} {i}")
        assert len(kept(f"ctr:{chatty}", f"ancient-{tag}")) == 3
        gitberth.open(page, "/settings#logs")
        page.locator("#logs-days").fill("7")
        page.locator("#logs-days").dispatch_event("change")
        page.locator("#logs").get_by_role("button", name="Save").click()
        said = flat(gitberth.snackbar(page, r"^Saved: logs are kept 7 days"))
        assert re.fullmatch(r"Saved: logs are kept 7 days, in at most 2 GB\. [\d,]+ older lines went\.", said), said
        assert kept(f"ctr:{chatty}", f"ancient-{tag}") == []
        assert kept(f"ctr:{chatty}", f"drain-{tag}"), "the new lines stay"
        assert gitberth.db.setting("logs.keepDays") == "7"
        assert not gitberth.errors(page), gitberth.errors(page)
    finally:
        try:
            remove_destinations(gitberth, page)
            gitberth.open(page, "/settings#logs")
            page.locator("#logs-days").fill("14")
            page.locator("#logs-days").dispatch_event("change")
            page.locator("#logs").get_by_role("button", name="Save").click()
            gitberth.snackbar(page, r"^Saved: logs are kept 14 days")
        finally:
            syslog.close()
            http.close()
            docker("rm", "-fv", LOKI, chatty, check=False)
