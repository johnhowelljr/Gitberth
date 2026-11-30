"""Scenario 48: vercel.json's routing and www redirects (A5).

- A static site (index.html, about.html, post.html) whose vercel.json has redirects (a :slug one that isn't permanent, an
  absolute one with statusCode 301, one with has on a header, and one Gitberth can't do), a rewrite, headers and
  cleanUrls: checked over its LAN port, where nginx in its own image applies them. The deploy log says what's applied,
  and the rule Gitberth can't do has its "Skipped:" line.
- The test app (a Python server with its own Dockerfile: an app that serves itself, as a Node or Next.js one does) with a
  redirect, a rewrite and a header in vercel.json: its domain goes through Gitberth's edge (gitberth-edge, Gitberth's
  helper, on Gitberth's network and published on 127.0.0.1 only). The rules apply there, through Cloudflare's edge and
  the tunnel, and with a Host header straight to the edge's port; its LAN port is the app itself, without them. The
  Domains card and the deploy log say so.
- A www redirect: the static site's apex domain with Redirect www.<zone> here turned on: www.<zone> gets a DNS record and a
  tunnel route to the edge, and answers 308 to https://<zone> with the path and query kept. Turned off, both go.
- With no domain needing it, the edge goes.

Left to the unit tests (VercelRoutingTests): every pattern, condition and destination form, legacy routes, quoting, and
what's skipped and why.
"""
import http.client
import json
import re
import urllib.parse
from types import SimpleNamespace

import pytest

from e2e.engine import docker
from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique
from test_12_commit_statuses import add_domain, domains_turned_on

EDGE = "gitberth-edge"
CARD = "section[aria-labelledby='gb-domains-title']"

STATIC_VERCEL = {
    "cleanUrls": True,
    "redirects": [
        {"source": "/old/:slug", "destination": "/new/:slug", "permanent": False},
        {"source": "/docs", "destination": "https://example.com/docs", "statusCode": 301},
        {"source": "/beta", "destination": "/about", "has": [{"type": "header", "key": "X-E2E", "value": "yes"}]},
        {"source": "/obj", "destination": "/about", "has": [{"type": "header", "key": "x-e2e", "value": {"eq": "yes"}}]},
    ],
    "rewrites": [{"source": "/blog/:slug", "destination": "/post.html"}],
    "headers": [
        {"source": "/(.*)", "headers": [{"key": "X-Gitberth-Test", "value": "static"}]},
        {"source": "/about", "headers": [{"key": "Cache-Control", "value": "no-store"}]},
    ],
}

SERVER_VERCEL = {
    "redirects": [{"source": "/old", "destination": "/", "permanent": False}],
    # The test app has no /hello (404), so the edge serves its /health instead; /env is the app's own, never rewritten.
    "rewrites": [{"source": "/hello", "destination": "/health"}, {"source": "/env", "destination": "/health"}],
    "headers": [{"source": "/(.*)", "headers": [{"key": "X-Gitberth-Edge", "value": "yes"}]}],
}


def flat(text):
    return " ".join((text or "").split())


def raw(base, path, headers=None):
    """One GET that follows no redirect: (status, headers by lower-case name, body)."""
    u = urllib.parse.urlsplit(base)
    conn = http.client.HTTPConnection(u.hostname, u.port, timeout=20)
    try:
        conn.request("GET", path, headers=headers or {})
        r = conn.getresponse()
        return r.status, {k.lower(): v for k, v in r.getheaders()}, r.read().decode("utf-8", "replace")
    finally:
        conn.close()


def wait_raw(base, path, check, what, headers=None, timeout=60):
    return until(lambda: (lambda r: r if check(r) else None)(raw(base, path, headers)), timeout, what, interval=1,
                 seen=lambda: raw(base, path, headers)[:2])


def low(result):
    """A visit's headers by lower-case name."""
    return {k.lower(): v for k, v in (result.get("headers") or {}).items()}


def visit_until(cloudflare, url, check, what, headers=None, timeout=90):
    return until(lambda: (lambda r: r if check(r) else None)(cloudflare.visit(url, headers=headers)), timeout, what, interval=1,
                 seen=lambda: (lambda r: {"status": r.get("status"), "error": r.get("error"), "location": low(r).get("location"),
                                          "route": (r.get("route") or {}).get("cloudflared")})(cloudflare.visit(url, headers=headers)))


def card_text(gitberth, page, app, wanted):
    """The Domains card's text once it says what's wanted (Check again until it does)."""
    gitberth.open(page, f"/apps/{app.key}/network")
    card = page.locator(CARD)

    def said():
        text = flat(card.inner_text())
        if wanted in text:
            return text
        again = card.get_by_role("button", name="Check again")
        if again.is_enabled():
            again.click()
        return None

    return until(said, 90, f"the Domains card to say {wanted!r}", interval=3, seen=lambda: flat(card.inner_text()))


def edge_port():
    out = docker("port", EDGE, "80/tcp").strip().splitlines()
    return int(out[0].rsplit(":", 1)[1])


def edge_inspect():
    """gitberth-edge's docker inspect, or None while there's none."""
    found = json.loads(docker("container", "inspect", EDGE, check=False).strip() or "[]")
    return found[0] if found else None


@pytest.fixture(scope="module")
def world(gitberth, github, cloudflare, standins):
    zone = f"{unique('vr')}.test"
    cloudflare.zone(zone)
    with domains_turned_on(gitberth, gitberth.new_page, cloudflare):
        with own_apps(gitberth, standins, "vercel-routing") as (page, made):
            site_repo = github.create_repo(unique("vrsite"), template="", files={
                "index.html": "<h1>vr home</h1>\n", "about.html": "<h1>vr about</h1>\n", "post.html": "<h1>vr post</h1>\n",
                "vercel.json": json.dumps(STATIC_VERCEL, indent=2),
            })
            site = made.track(gitberth.create_git_app(page, site_repo.url))
            site_deploy = gitberth.wait_deploy(site.id, timeout=420)
            server_repo = github.create_repo(unique("vrapp"), files={"marker.txt": "vercel routing", "vercel.json": json.dumps(SERVER_VERCEL, indent=2)})
            server = made.track(gitberth.create_git_app(page, server_repo.url))
            server_deploy = gitberth.wait_deploy(server.id, timeout=420)
            yield SimpleNamespace(page=page, made=made, zone=zone, site=site, server=server,
                                  site_log=gitberth.deploy_log(site_deploy["Id"]), server_log=gitberth.deploy_log(server_deploy["Id"]),
                                  site_lan=gitberth.lan_url(site.id), server_lan=gitberth.lan_url(server.id))


class TestStaticSite:
    """The site's own nginx applies the rules, on its LAN port."""

    def test_redirects_rewrites_headers_and_clean_urls_apply_on_the_lan_port(self, world):
        w = world
        home = wait_raw(w.site_lan, "/", lambda r: r[0] == 200, "the static site to answer")
        assert "vr home" in home[2] and home[1].get("x-gitberth-test") == "static", home
        status, headers, _ = raw(w.site_lan, "/old/hello?a=1")
        assert (status, headers.get("location")) == (307, "/new/hello?a=1"), (status, headers)
        status, headers, _ = raw(w.site_lan, "/docs")
        assert (status, headers.get("location")) == (301, "https://example.com/docs"), (status, headers)
        # cleanUrls: the .html address redirects, and the clean one serves the file, with its own header too.
        status, headers, _ = raw(w.site_lan, "/about.html?x=1")
        assert (status, headers.get("location")) == (308, "/about?x=1"), (status, headers)
        status, headers, body = raw(w.site_lan, "/about")
        assert status == 200 and "vr about" in body, (status, body)
        assert headers.get("cache-control") == "no-store" and headers.get("x-gitberth-test") == "static", headers
        # Never to another site: //evil.example/ and /\evil.example/ are one to a browser.
        for path in ("//evil.example/about.html", "/\\evil.example/about.html"):
            status, headers, _ = raw(w.site_lan, path)
            assert not (headers.get("location") or "").startswith(("//", "/\\")), (path, status, headers)
        # A rewrite serves another file at the address; the files come first.
        status, _, body = raw(w.site_lan, "/blog/first-post")
        assert status == 200 and "vr post" in body, (status, body)
        # has: only with the header.
        assert raw(w.site_lan, "/beta")[0] == 404
        status, headers, _ = raw(w.site_lan, "/beta", {"X-E2E": "yes"})
        assert (status, headers.get("location")) == (308, "/about"), (status, headers)

    def test_the_deploy_log_says_what_applies_and_what_was_skipped(self, world):
        log = world.site_log
        assert "Routing from vercel.json: 4 redirects" not in log, "the rule Gitberth can't do was counted"
        assert ("Routing from vercel.json: 3 redirects, 1 rewrite, 2 header rules and clean URLs. It's in the site's nginx config, "
                "so it applies on the LAN port and on every domain.") in log, log[-3000:]
        assert "Skipped: the redirect from /obj: its has header item #1 gives its value as an object, which Gitberth can't match yet." in log, log[-3000:]
        # nginx checks the configuration as the image is built (the Dockerfile the log shows).
        assert "| RUN nginx -t" in log and "# Routing from vercel.json, written by Gitberth." in log, log[-3000:]


class TestAppWithItsOwnServer:
    """An app that serves itself gets its rules on its domains, through Gitberth's edge."""

    @pytest.fixture(scope="class")
    def routed(self, world, gitberth, cloudflare):
        w = world
        w.server_host = f"app.{w.zone}"
        add_domain(gitberth, w.page, w.server, w.server_host)
        w.edge = until(lambda: (lambda c: c if c and c["State"]["Running"] else None)(edge_inspect()), 60, "Gitberth's edge to run")
        w.edge_port = edge_port()
        w.rule = next((r for r in cloudflare.rules_for(w.server_host) if not r.get("path")), None)
        cloudflare.wait_runs()
        w.card = card_text(gitberth, w.page, w.server, "through Gitberth's edge with vercel.json's rules")
        return w

    def test_the_edge_is_gitberths_helper_on_its_network_published_on_127_0_0_1_only(self, routed):
        w = routed
        assert w.edge["Config"]["Labels"].get("gitberth.helper") == "edge", w.edge["Config"]["Labels"]
        bindings = w.edge["HostConfig"]["PortBindings"]["80/tcp"]
        assert [b["HostIp"] for b in bindings] == ["127.0.0.1"], bindings
        app_networks = set(json.loads(docker("container", "inspect", w.server.container))[0]["NetworkSettings"]["Networks"])
        assert app_networks & set(w.edge["NetworkSettings"]["Networks"]), (app_networks, w.edge["NetworkSettings"]["Networks"])
        assert w.rule["service"] == f"http://127.0.0.1:{w.edge_port}", w.rule

    def test_the_rules_apply_on_the_domain_through_the_tunnel_and_the_edge(self, routed, cloudflare):
        w = routed
        url = f"https://{w.server_host}"
        home = visit_until(cloudflare, url + "/", lambda r: r.get("status") == 200, "the app's domain to answer through the edge")
        assert "gbe2e-testapp" in home["body"] and low(home).get("x-gitberth-edge") == "yes", home
        moved = cloudflare.visit(url + "/old")
        assert (moved["status"], low(moved).get("location")) == (307, "/"), moved
        rewritten = cloudflare.visit(url + "/hello")
        assert rewritten["status"] == 200 and '"ok": true' in rewritten["body"], rewritten
        # The app answers /env itself, so that rewrite never applies: Vercel looks at the app's own addresses first.
        own = cloudflare.visit(url + "/env")
        assert own["status"] == 200 and "PATH" in own["body"], own

    def test_a_host_header_straight_to_the_edges_port_gets_the_same(self, routed):
        w = routed
        body = docker("exec", EDGE, "wget", "-q", "-O", "-", "--header", f"Host: {w.server_host}", "http://127.0.0.1/hello")
        assert '"ok": true' in body, body
        # Any other host: the edge serves nothing of anyone's.
        out = docker("exec", EDGE, "wget", "-q", "-S", "-O", "-", "--header", "Host: gitberth.invalid", "http://127.0.0.1/", check=False)
        assert "gbe2e-testapp" not in out, out

    def test_the_lan_port_is_the_app_itself_and_the_card_and_log_say_so(self, routed):
        w = routed
        status, headers, _ = raw(w.server_lan, "/old")
        assert status == 404 and "x-gitberth-edge" not in headers, (status, headers)
        assert "apply on these domains, through Gitberth's edge. The LAN port is the app itself, without them." in w.card, w.card
        assert ("Routing from vercel.json: 1 redirect, 2 rewrites and 1 header rule. It applies on the app's domains, through Gitberth's "
                "edge. The LAN port is the app itself.") in w.server_log, w.server_log[-3000:]


class TestWwwRedirect:
    """The apex domain's other name, www, redirects to it through the edge."""

    def toggle(self, gitberth, page, app, host, twin, yes):
        gitberth.open(page, f"/apps/{app.key}/network")
        switch = page.locator(CARD).get_by_role("switch", name=f"Redirect {twin} to {host}")
        until(lambda: switch.count() > 0 and switch.is_enabled(), 60, "the www redirect switch", seen=lambda: flat(page.locator(CARD).inner_text()))
        switch.click()
        gitberth.confirm(page, yes)
        return gitberth.snackbar(page, re.escape(twin))

    @pytest.fixture(scope="class")
    def redirecting(self, world, gitberth, cloudflare):
        w = world
        w.apex, w.www = w.zone, f"www.{w.zone}"
        add_domain(gitberth, w.page, w.site, w.apex)
        w.on_said = self.toggle(gitberth, w.page, w.site, w.apex, w.www, "Redirect")
        w.www_rules = until(lambda: cloudflare.rules_for(w.www) or None, 30, f"a tunnel route for {w.www}")
        w.www_records = until(lambda: cloudflare.dns_records(w.www) or None, 30, f"a DNS record for {w.www}")
        cloudflare.wait_runs()
        w.moved = visit_until(cloudflare, f"https://{w.www}/about?x=1", lambda r: r.get("status") == 308, f"{w.www} to redirect")
        w.card = card_text(gitberth, w.page, w.site, f"{w.www} redirects to {w.apex} (308).")
        return w

    def test_the_other_name_gets_its_record_and_route_and_answers_308_to_the_domain(self, redirecting):
        w = redirecting
        assert w.on_said == f"{w.www} redirects to {w.apex} now.", w.on_said
        assert [r["service"] for r in w.www_rules] == [f"http://127.0.0.1:{edge_port()}"], w.www_rules
        tunnel = w.www_records[0]["content"]
        assert w.www_records[0]["type"] == "CNAME" and tunnel.endswith(".cfargotunnel.com"), w.www_records
        assert low(w.moved).get("location") == f"https://{w.apex}/about?x=1", w.moved
        assert f"Redirect {w.www} here" in w.card, w.card

    def test_turned_off_its_route_and_record_go(self, redirecting, gitberth, cloudflare):
        w = redirecting
        said = self.toggle(gitberth, w.page, w.site, w.apex, w.www, "Stop redirecting")
        assert said == f"{w.www} doesn't redirect to {w.apex} any more.", said
        until(lambda: not cloudflare.rules_for(w.www), 30, f"{w.www}'s route to go", seen=lambda: cloudflare.rules_for(w.www))
        until(lambda: not cloudflare.dns_records(w.www), 30, f"{w.www}'s DNS record to go", seen=lambda: cloudflare.dns_records(w.www))


def test_with_no_domain_needing_it_the_edge_goes(world, gitberth):
    w = world
    for app in (w.server, w.site):
        if gitberth.db.app(app.slug) is not None:
            gitberth.wait_idle(app.id, timeout=300)
            gitberth.delete_app(w.page, app)
    until(lambda: edge_inspect() is None, 90, "Gitberth's edge to go",
          seen=lambda: docker("ps", "-a", "--filter", f"name={EDGE}", "--format", "{{.Names}} {{.Status}}"))
