"""Scenario 67: every domain through Gitberth's edge, and its traffic counted (C1).

- A server app (tests/e2e/apps/edge: a Python server with its own Dockerfile and no vercel.json) and a static site, each
  with a domain. Neither has rules, yet both move onto the edge by themselves: the tunnel's route for each domain goes to
  the edge once the edge answers for it as the app does, and each answers through Cloudflare's edge, the tunnel and the
  edge. The Domains card says so.
- The app gets each request as it came: its Host, X-Forwarded-For/Proto/Host, Cloudflare's CF-Connecting-IP and
  CF-IPCountry. A WebSocket upgrades and echoes, and server-sent events come as they're sent, not held back, asked of the
  edge's port with the domain's Host from cloudflared's network.
- Requests made here show up in get_app_analytics over the HTTP API: requests, page views, a visitor, a 500 and its path,
  and the country Cloudflare sent.
- "Through Gitberth's edge" turned off on the Domains card sends the app's domain straight to it again, and it still
  answers.

Left to the unit tests (EdgeAnalyticsTests): the edge's configuration for every kind of app, the move's checks and holds,
tunnel settings that keep an app off the edge, log line parsing, page views, bots, salts, retention and the report.
"""
import json
from types import SimpleNamespace

import pytest

from e2e.engine import docker
from e2e.net import call
from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique
from test_12_commit_statuses import add_domain, domains_turned_on
from test_29_mcp import make_token

EDGE = "gitberth-edge"
TUNNEL = "cloudflare-tunnel"
CARD = "section[aria-labelledby='gb-domains-title']"
BROWSER = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36"


def edge_port():
    out = docker("port", EDGE, "80/tcp").strip().splitlines()
    return int(out[0].rsplit(":", 1)[1])


def low(result):
    return {k.lower(): v for k, v in (result.get("headers") or {}).items()}


def every_path_rule(cloudflare, host):
    return next((r for r in cloudflare.rules_for(host) if not r.get("path")), None)


def through_edge(cloudflare, host):
    """The domain's route goes to the edge (cloudflared is on the host's network: its port on 127.0.0.1)."""
    rule = every_path_rule(cloudflare, host)
    try:
        return rule is not None and rule["service"] == f"http://127.0.0.1:{edge_port()}"
    except (IndexError, ValueError):
        return False


def api(gitberth, token, tool, args):
    status, _, text = call("POST", gitberth.url(f"/api/v1/tools/{tool}"), body=args, headers={"Authorization": f"Bearer {token}"}, timeout=120)
    try:
        return status, json.loads(text)
    except ValueError:
        return status, text


def visit(cloudflare, url, **kwargs):
    headers = {"User-Agent": BROWSER, "Accept": "text/html"}
    headers.update(kwargs.pop("headers", {}) or {})
    return cloudflare.visit(url, headers=headers, **kwargs)


@pytest.fixture(scope="module")
def world(gitberth, github, cloudflare, standins):
    zone = f"{unique('ea')}.test"
    cloudflare.zone(zone)
    with domains_turned_on(gitberth, gitberth.new_page, cloudflare):
        with own_apps(gitberth, standins, "edge-analytics") as (page, made):
            server = made.track(gitberth.create_git_app(page, github.create_repo(unique("eaapp"), template="edge").url))
            gitberth.wait_deploy(server.id, timeout=420)
            site = made.track(gitberth.create_git_app(page, github.create_repo(unique("easite"), template="", files={
                "index.html": "<!doctype html><title>ea</title><h1>ea site</h1>\n"}).url))
            gitberth.wait_deploy(site.id, timeout=420)
            w = SimpleNamespace(page=page, zone=zone, server=server, site=site, server_host=f"app.{zone}", site_host=f"site.{zone}")
            add_domain(gitberth, page, server, w.server_host)
            add_domain(gitberth, page, site, w.site_host)
            # Neither has rules: each goes into the edge first, and its route follows once the edge answers for it.
            until(lambda: through_edge(cloudflare, w.server_host) and through_edge(cloudflare, w.site_host), 120,
                  "both domains' routes to move onto Gitberth's edge", interval=2,
                  seen=lambda: [every_path_rule(cloudflare, h) for h in (w.server_host, w.site_host)])
            cloudflare.wait_runs()
            w.token, _ = make_token(gitberth, page, unique("ea"), "Admin")
            yield w


def test_both_domains_answer_through_the_edge_and_the_card_says_so(world, gitberth, cloudflare):
    w = world
    home = until(lambda: (lambda r: r if r.get("status") == 200 else None)(visit(cloudflare, f"https://{w.server_host}/")), 60,
                 "the app's domain to answer through the edge", interval=1)
    assert "edge /" in home["body"], home
    page = visit(cloudflare, f"https://{w.site_host}/")
    assert page["status"] == 200 and "ea site" in page["body"], page
    gitberth.open(w.page, f"/apps/{w.server.key}/network")
    card = w.page.locator(CARD)
    until(lambda: "through Gitberth's edge" in " ".join(card.inner_text().split()), 60, "the Domains card to say the edge",
          seen=lambda: card.inner_text())
    switch = card.get_by_role("switch", name="Through Gitberth's edge")
    assert switch.get_attribute("aria-checked") == "true"


def test_the_app_gets_the_request_as_it_came(world, cloudflare):
    w = world
    seen = visit(cloudflare, f"https://{w.server_host}/headers", client_ip="198.51.100.23")
    assert seen["status"] == 200, seen
    headers = json.loads(seen["body"])
    assert headers["host"] == w.server_host, headers
    assert headers["x-forwarded-host"] == w.server_host, headers
    assert headers["x-forwarded-proto"] == "https", headers
    assert "198.51.100.23" in headers["x-forwarded-for"], headers
    assert headers["cf-connecting-ip"] == "198.51.100.23", headers
    assert headers["cf-ipcountry"] == "US", headers


# Run in cloudflared's container (on the host's network, as cloudflared reaches the edge): a WebSocket echo and the
# server-sent events' timing, straight to the edge's port with the domain's Host.
PROBE = r"""
import base64, os, socket, sys, time
host, port = sys.argv[1], int(sys.argv[2])
s = socket.create_connection(("127.0.0.1", port), timeout=15)
key = base64.b64encode(os.urandom(16)).decode()
s.sendall(f"GET /ws HTTP/1.1\r\nHost: {host}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n".encode())
head = b""
while b"\r\n\r\n" not in head:
    head += s.recv(1)
status = head.split(b"\r\n")[0].decode()
mask = os.urandom(4)
msg = b"hello edge"
s.sendall(bytes([0x81, 0x80 | len(msg)]) + mask + bytes(b ^ mask[i % 4] for i, b in enumerate(msg)))
frame = s.recv(2)
echo = s.recv(frame[1] & 0x7F)
s.close()
print("ws", status, echo.decode())
s = socket.create_connection(("127.0.0.1", port), timeout=15)
start = time.time()
s.sendall(f"GET /sse HTTP/1.1\r\nHost: {host}\r\nAccept: text/event-stream\r\nConnection: close\r\n\r\n".encode())
got, first = b"", None
while True:
    part = s.recv(4096)
    if not part:
        break
    got += part
    if first is None and b"data: one" in got:
        first = time.time() - start
    if b"data: two" in got:
        break
s.close()
print("sse", round(first or -1, 2), round(time.time() - start, 2), b"data: two" in got)
"""


def test_a_websocket_and_server_sent_events_go_through_as_they_come(world):
    w = world
    out = docker("exec", TUNNEL, "python3", "-c", PROBE, w.server_host, str(edge_port())).strip().splitlines()
    ws = next(line for line in out if line.startswith("ws "))
    assert ws.startswith("ws HTTP/1.1 101") and ws.endswith("hello edge"), out
    _, first, total, two = next(line for line in out if line.startswith("sse ")).split()
    # The first event comes at once, while the app waits two seconds before the second: the edge holds nothing back.
    assert 0 <= float(first) < 1.5 and float(total) >= 1.9 and two == "True", out


def test_the_requests_made_here_are_counted(world, gitberth, cloudflare):
    w = world
    base = f"https://{w.server_host}"
    for path in ("/", "/", "/about"):
        assert visit(cloudflare, base + path, client_ip="203.0.113.77")["status"] == 200
    assert visit(cloudflare, base + "/boom", client_ip="203.0.113.77")["status"] == 500

    def counted():
        status, report = api(gitberth, w.token, "get_app_analytics", {"app": w.server.key, "range": "1h"})
        assert status == 200, report
        t = report["totals"]
        ok = (t["requests"] >= 4 and t["page_views"] >= 3 and t["visitors"] >= 1 and t["status_5xx"] >= 1
              and any(c["name"] == "US" for c in report["countries"]) and any(e["path"] == "/boom" for e in report["errors"])
              and any(p["name"] == "/about" for p in report["top_pages"]))
        return report if ok else None

    report = until(counted, 60, "the requests to be counted", interval=3,
                   seen=lambda: api(gitberth, w.token, "get_app_analytics", {"app": w.server.key, "range": "1h"})[1])
    assert report["range"] == "1h" and report["step_minutes"] == 1 and len(report["series"]) == 60, report
    assert report["totals"]["error_rate"] > 0, report
    assert report.get("note") is None, report


def test_the_straight_switch_takes_the_app_off_the_edge(world, gitberth, cloudflare):
    w = world
    gitberth.open(w.page, f"/apps/{w.server.key}/network")
    card = w.page.locator(CARD)
    switch = card.get_by_role("switch", name="Through Gitberth's edge")
    switch.wait_for()
    switch.click()
    gitberth.snackbar(w.page, "go straight to it now")
    until(lambda: (lambda r: r is not None and r["service"] != f"http://127.0.0.1:{edge_port()}")(every_path_rule(cloudflare, w.server_host)),
          60, "the app's route to go straight to it", interval=2, seen=lambda: every_path_rule(cloudflare, w.server_host))
    cloudflare.wait_runs()
    again = until(lambda: (lambda r: r if r.get("status") == 200 else None)(visit(cloudflare, f"https://{w.server_host}/")), 60,
                  "the app to answer straight", interval=1)
    assert "edge /" in again["body"], again
    status, report = api(gitberth, w.token, "get_app_analytics", {"app": w.server.key, "range": "1h"})
    assert status == 200 and "straight to it" in (report.get("note") or ""), report
    # The static site keeps going through the edge.
    assert through_edge(cloudflare, w.site_host)
