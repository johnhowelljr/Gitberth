"""Scenario 48: vercel.json's routing and www redirects (A5, and the leftovers of lo-E).

- A static site (index.html, about.html, post.html, feed) whose vercel.json has redirects (a :slug one that isn't
  permanent, an absolute one with statusCode 301, one with has on a header, one whose has value is an object), a rewrite
  and a rewrite with its own statusCode, headers (a Content-Type among them), cleanUrls and older routes (a status answer
  and an error page): checked over its LAN port, where nginx in its own image applies them. The deploy log says what's
  applied.
- The test app (a Python server with its own Dockerfile: an app that serves itself, as a Node or Next.js one does) with a
  redirect, a rewrite and a header in vercel.json: its domain goes through Gitberth's edge (gitberth-edge, Gitberth's
  helper, on Gitberth's network and published on 127.0.0.1 only). The rules apply there, through Cloudflare's edge and
  the tunnel, and with a Host header straight to the edge's port; its LAN port is the app itself, without them. The
  Domains card and the deploy log say so.
- A Compose app from a repo (its web service a plain file server, Python's http.server, built from the repo) whose vercel.json has cleanUrls
  (/page is the app's page.html, asked for after its 404), a Content-Type in place of the app's, a redirect with $1 (Compose
  reads $ as a variable), a has value given as an object (pre, suf, gte), a rewrite with statusCode 410, and older routes
  (POST only, an error page): all at the edge, on its web service's domain.
- A www redirect: the static site's apex domain with Redirect www.<zone> here turned on: www.<zone> gets a DNS record and a
  tunnel route to the edge, and answers 308 to https://<zone> with the path and query kept. Turned off, both go. Then the
  same with the set_domain_redirect tool over the HTTP API, with an Admin token.
- An app whose rules nginx refuses (a lookbehind PCRE2 can't take): only it is left out. Its domain goes straight to it;
  its Domains card, its deploy log and Gitberth's log say so; the other apps keep their rules and the redirect keeps working.
- The edge stays while any app's domain goes through it, rules or not: with the apps that have rules gone, the static
  site's domain still answers through it. With that last domain removed, the edge goes.

Left to the unit tests (VercelRoutingTests): every pattern, condition and destination form, the number comparisons, every
phase of the older routes, quoting, and what's skipped and why. The nginx the generator writes was also checked for real,
case by case, in the rig's engine (the builder's notes).
"""
import http.client
import json
import re
import time
import urllib.parse
from types import SimpleNamespace

import pytest

from e2e.edge import EDGE, edge_inspect, edge_port, sent_to_edge, wait_through_edge
from e2e.engine import docker
from e2e.net import call
from e2e.wait import stays, until
from test_02_pull_request_previews import own_apps, unique
from test_12_commit_statuses import add_domain, domains_turned_on
from test_28_compose import created_app
from test_29_mcp import make_token

CARD = "section[aria-labelledby='gb-domains-title']"

STATIC_VERCEL = {
    "cleanUrls": True,
    "redirects": [
        {"source": "/old/:slug", "destination": "/new/:slug", "permanent": False},
        {"source": "/docs", "destination": "https://example.com/docs", "statusCode": 301},
        {"source": "/beta", "destination": "/about", "has": [{"type": "header", "key": "X-E2E", "value": "yes"}]},
        {"source": "/obj", "destination": "/about", "has": [{"type": "header", "key": "x-e2e", "value": {"eq": "yes"}}]},
    ],
    "rewrites": [
        {"source": "/blog/:slug", "destination": "/post.html"},
        {"source": "/retired", "destination": "/post.html", "statusCode": 410},
        # Gitberth's own container, by its network's name: kept (it has a dot), but it has no public address.
        {"source": "/inside/:path*", "destination": "http://gitberth.gitberth:8080/:path*"},
    ],
    "headers": [
        {"source": "/(.*)", "headers": [{"key": "X-Gitberth-Test", "value": "static"}]},
        {"source": "/about", "headers": [{"key": "Cache-Control", "value": "no-store"}]},
        {"source": "/feed", "headers": [{"key": "Content-Type", "value": "application/rss+xml"}]},
    ],
    "routes": [
        {"src": "/legacy", "status": 410},
        {"handle": "error"},
        {"src": "/missing/(.*)", "dest": "/about.html", "status": 404},
    ],
}

SERVER_VERCEL = {
    "redirects": [{"source": "/old", "destination": "/", "permanent": False}],
    # The test app has no /hello (404), so the edge serves its /health instead; /env is the app's own, never rewritten.
    "rewrites": [{"source": "/hello", "destination": "/health"}, {"source": "/env", "destination": "/health"}],
    "headers": [{"source": "/(.*)", "headers": [{"key": "X-Gitberth-Edge", "value": "yes"}]}],
}

# A Compose app whose web service is a plain file server: it has page.html, not /page, and answers 404 for anything else.
# Its services are built (from the rig's python image, which stays: deleting the app takes the images its services ran).
COMPOSE_SITE = """services:
  web:
    build: .
    ports:
      - "8000:8000"
  idle:
    build: .
    command: ["sleep", "infinity"]
"""

COMPOSE_DOCKERFILE = """FROM python:3.12-alpine
COPY site /srv
CMD ["python3", "-m", "http.server", "8000", "--directory", "/srv"]
"""

COMPOSE_VERCEL = {
    "cleanUrls": True,
    "headers": [
        {"source": "/feed", "headers": [{"key": "Content-Type", "value": "application/rss+xml"}]},
        {"source": "/(.*)", "headers": [{"key": "X-Gitberth-Compose", "value": "yes"}]},
    ],
    "redirects": [
        {"source": "/old/(.*)", "destination": "/new/$1", "permanent": False},
        {"source": "/vip", "destination": "/page", "has": [
            {"type": "header", "key": "x-tier", "value": {"pre": "gold", "suf": "-member"}},
            {"type": "query", "key": "n", "value": {"gte": 10}}]},
    ],
    "rewrites": [{"source": "/gone", "destination": "/page.html", "statusCode": 410}],
    "routes": [
        {"src": "/form", "methods": ["POST"], "status": 303, "headers": {"Location": "/page"}},
        {"handle": "error"},
        {"src": "/docs/(.*)", "dest": "/notfound.html", "status": 404},
    ],
}

# Gitberth takes this rule (.NET compiles it), and nginx's PCRE2 doesn't: a lookbehind of no set length.
BAD_VERCEL = {"headers": [{"source": "/(.*)", "headers": [{"key": "X-Gitberth-Bad", "value": "yes"}],
                           "has": [{"type": "header", "key": "x-refuse", "value": "(?<=a+)b"}]}]}


def flat(text):
    return " ".join((text or "").split())


def raw(base, path, headers=None, method="GET"):
    """One request that follows no redirect: (status, headers by lower-case name, body)."""
    u = urllib.parse.urlsplit(base)
    conn = http.client.HTTPConnection(u.hostname, u.port, timeout=20)
    try:
        conn.request(method, path, headers=headers or {})
        r = conn.getresponse()
        return r.status, {k.lower(): v for k, v in r.getheaders()}, r.read().decode("utf-8", "replace")
    finally:
        conn.close()


def every(base, path, name):
    """Every value of a header in one answer (to tell one Content-Type from two)."""
    u = urllib.parse.urlsplit(base)
    conn = http.client.HTTPConnection(u.hostname, u.port, timeout=20)
    try:
        conn.request("GET", path)
        r = conn.getresponse()
        r.read()
        return [v for k, v in r.getheaders() if k.lower() == name]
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


def api(gitberth, token, tool, args):
    """POST /api/v1/tools/<tool>: (status, the JSON answer or the text)."""
    status, _, text = call("POST", gitberth.url(f"/api/v1/tools/{tool}"), body=args, headers={"Authorization": f"Bearer {token}"}, timeout=120)
    try:
        return status, json.loads(text)
    except ValueError:
        return status, text


@pytest.fixture(scope="module")
def world(gitberth, github, cloudflare, standins):
    zone = f"{unique('vr')}.test"
    cloudflare.zone(zone)
    with domains_turned_on(gitberth, gitberth.new_page, cloudflare):
        with own_apps(gitberth, standins, "vercel-routing") as (page, made):
            site_repo = github.create_repo(unique("vrsite"), template="", files={
                "index.html": "<h1>vr home</h1>\n", "about.html": "<h1>vr about</h1>\n", "post.html": "<h1>vr post</h1>\n",
                "feed": "<rss version=\"2.0\"></rss>\n", "vercel.json": json.dumps(STATIC_VERCEL, indent=2),
            })
            site = made.track(gitberth.create_git_app(page, site_repo.url))
            site_deploy = gitberth.wait_deploy(site.id, timeout=420)
            server_repo = github.create_repo(unique("vrapp"), files={"marker.txt": "vercel routing", "vercel.json": json.dumps(SERVER_VERCEL, indent=2)})
            server = made.track(gitberth.create_git_app(page, server_repo.url))
            server_deploy = gitberth.wait_deploy(server.id, timeout=420)
            yield SimpleNamespace(page=page, made=made, zone=zone, site=site, server=server, github=github,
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
        # has: only with the header, given as text or as an object.
        assert raw(w.site_lan, "/beta")[0] == 404
        status, headers, _ = raw(w.site_lan, "/beta", {"X-E2E": "yes"})
        assert (status, headers.get("location")) == (308, "/about"), (status, headers)
        status, headers, _ = raw(w.site_lan, "/obj", {"X-E2E": "yes"})
        assert (status, headers.get("location")) == (308, "/about"), (status, headers)

    def test_content_type_a_rewrites_status_and_the_older_routes_apply_on_the_lan_port(self, world):
        w = world
        # The file's type is the rule's, once: nginx's own (from no extension) isn't sent too.
        assert every(w.site_lan, "/feed", "content-type") == ["application/rss+xml"]
        status, _, body = raw(w.site_lan, "/retired")
        assert status == 410 and "vr post" in body, (status, body)
        # Older routes: a status answer (src matches in any case, as on Vercel), and an error page with the error's status.
        assert raw(w.site_lan, "/legacy")[0] == 410
        assert raw(w.site_lan, "/LEGACY")[0] == 410
        status, _, body = raw(w.site_lan, "/missing/thing")
        assert status == 404 and "vr about" in body, (status, body)
        status, _, body = raw(w.site_lan, "/nothing-here")
        assert status == 404 and "vr about" not in body, (status, body)

    def test_a_rewrite_to_a_name_with_no_public_address_reaches_nothing(self, world, gitberth):
        w = world
        # The site's nginx looks nothing up itself: the rewrite goes to the addresses Gitberth checked, and gitberth.gitberth
        # has no public one, so it's a 502, never Gitberth's page.
        status, _, body = raw(w.site_lan, "/inside/login")
        assert status == 502 and "gitberth" not in body.lower(), (status, body[:300])
        # Its image names that site, and Gitberth wrote the site's upstream (down) into the container as it started.
        labels = json.loads(docker("container", "inspect", "--format", "{{json .Config.Labels}}", w.site.container))
        assert labels.get("gitberth.proxies") == "http://gitberth.gitberth:8080", labels
        upstreams = docker("exec", w.site.container, "cat", "/etc/nginx/conf.d/gitberth-proxies.conf")
        assert " http://gitberth.gitberth:8080\n" in upstreams and "server 127.0.0.1:9 down;" in upstreams, upstreams
        assert "resolver" not in docker("exec", w.site.container, "cat", "/etc/nginx/conf.d/default.conf")
        until(lambda: "'s rewrites to gitberth.gitberth go to the addresses Gitberth checked" in gitberth.logs(), 60,
              "Gitberth to write the site's upstreams into its container", seen=lambda: gitberth.logs(tail=20))

    def test_the_deploy_log_says_what_applies(self, world):
        log = world.site_log
        assert ("Routing from vercel.json: 4 redirects, 3 rewrites, 1 status answer, 3 header rules, 1 error page and clean URLs. "
                "It's in the site's nginx config, so it applies on the LAN port and on every domain.") in log, log[-3000:]
        assert ("Rewrites to gitberth.gitberth go only to the public addresses Gitberth finds for them: the ones it finds now are "
                "built in, and on this host it looks again as the site starts and every 5 minutes") in log, log[-3000:]
        assert ("warning: rewrites to gitberth.gitberth aren't proxied: Gitberth finds no public address for it, and the site "
                "reaches no other.") in log, log[-3000:]
        assert "Skipped:" not in log, log[-3000:]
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


class TestComposeAppAtTheEdge:
    """A Compose app's vercel.json applies at the edge, on its web service's domain, with what the edge does after a 404."""

    @pytest.fixture(scope="class")
    def composed(self, world, gitberth, cloudflare):
        w = world
        repo = w.github.create_repo(unique("vrcmp"), template="", files={
            "compose.yaml": COMPOSE_SITE, "Dockerfile": COMPOSE_DOCKERFILE, "vercel.json": json.dumps(COMPOSE_VERCEL, indent=2),
            "site/index.html": "<h1>compose home</h1>\n", "site/page.html": "<h1>compose page</h1>\n",
            "site/notfound.html": "<h1>compose not found</h1>\n", "site/feed": "<rss version=\"2.0\"></rss>\n",
        })
        gitberth.open(w.page, f"/apps/new?url={repo.url}")
        w.page.locator("section[aria-labelledby='gb-compose-title']").wait_for(timeout=180_000)
        w.page.locator("#git-name").wait_for()
        w.page.get_by_role("button", name="Create and deploy").click()
        w.compose = w.made.track(created_app(gitberth, w.page))
        w.compose_log = gitberth.deploy_log(gitberth.wait_deploy(w.compose.id, timeout=600)["Id"])
        w.compose_lan = gitberth.lan_url(w.compose.id)
        w.compose_host = f"cmp.{w.zone}"
        add_domain(gitberth, w.page, w.compose, w.compose_host)
        cloudflare.wait_runs()
        w.compose_card = card_text(gitberth, w.page, w.compose, "through Gitberth's edge with vercel.json's rules")
        return w

    def test_the_web_services_rules_and_what_follows_a_404_apply_at_the_edge(self, composed, cloudflare):
        w = composed
        url = f"https://{w.compose_host}"
        home = visit_until(cloudflare, url + "/", lambda r: r.get("status") == 200, "the Compose app's domain to answer through the edge")
        assert "compose home" in home["body"] and low(home).get("x-gitberth-compose") == "yes", home
        # cleanUrls: /page is the app's page.html, asked for once the app has nothing at /page; /page.html redirects to /page.
        page = cloudflare.visit(url + "/page")
        assert page["status"] == 200 and "compose page" in page["body"], page
        moved = cloudflare.visit(url + "/page.html")
        assert (moved["status"], low(moved).get("location")) == (308, "/page"), moved
        # Content-Type in place of the app's own.
        assert low(cloudflare.visit(url + "/feed")).get("content-type") == "application/rss+xml"
        # A redirect with $1: Compose reads $ as a variable in the file it runs, so Gitberth writes $$ there.
        old = cloudflare.visit(url + "/old/abc")
        assert (old["status"], low(old).get("location")) == (307, "/new/abc"), old
        # A has value given as an object: pre and suf on a header, gte on a query value.
        vip = cloudflare.visit(url + "/vip?n=10", headers={"X-Tier": "gold-member"})
        assert (vip["status"], low(vip).get("location")) == (308, "/page?n=10"), vip
        assert cloudflare.visit(url + "/vip?n=9", headers={"X-Tier": "gold-member"})["status"] == 404
        # A rewrite with its own statusCode.
        gone = cloudflare.visit(url + "/gone")
        assert gone["status"] == 410 and "compose page" in gone["body"], gone
        # Older routes: POST only, and an error page with the error's status.
        form = cloudflare.visit(url + "/form", method="POST", body="x=1")
        assert (form["status"], low(form).get("location")) == (303, "/page"), form
        assert cloudflare.visit(url + "/form")["status"] == 404
        missing = cloudflare.visit(url + "/docs/nothing")
        assert missing["status"] == 404 and "compose not found" in missing["body"], missing

    def test_the_lan_port_is_the_web_service_itself_and_the_log_and_card_say_so(self, composed):
        w = composed
        status, headers, _ = raw(w.compose_lan, "/old/abc")
        assert status == 404 and "x-gitberth-compose" not in headers, (status, headers)
        assert "apply on these domains, through Gitberth's edge." in w.compose_card, w.compose_card
        assert ("Routing from vercel.json: 3 redirects, 1 rewrite, 2 header rules, 1 error page and clean URLs. It applies on the app's "
                "domains, through Gitberth's edge.") in w.compose_log, w.compose_log[-3000:]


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


class TestRedirectOverTheApi:
    """set_domain_redirect, with an Admin token, does what the switch does."""

    def test_the_tool_turns_the_redirect_on_and_refuses_a_domain_with_no_other_name(self, world, gitberth, cloudflare):
        w = world
        w.apex, w.www = w.zone, f"www.{w.zone}"
        if not any(d["Hostname"] == w.apex for d in gitberth.db.query("SELECT Hostname FROM Domains WHERE AppId = ?", w.site.id)):
            add_domain(gitberth, w.page, w.site, w.apex)
        w.token_name = unique("vr-agent")
        w.token, _ = make_token(gitberth, w.page, w.token_name, "Admin")
        status, answer = api(gitberth, w.token, "set_domain_redirect", {"app": w.site.key, "hostname": w.apex, "on": True})
        assert status == 200, (status, answer)
        assert (answer["redirect_from"], answer["redirect"], answer["message"]) == (w.www, True, f"{w.www} redirects to {w.apex} now."), answer
        rules = until(lambda: cloudflare.rules_for(w.www) or None, 30, f"a tunnel route for {w.www}")
        assert [r["service"] for r in rules] == [f"http://127.0.0.1:{edge_port()}"], rules
        cloudflare.wait_runs()
        moved = visit_until(cloudflare, f"https://{w.www}/x?y=1", lambda r: r.get("status") == 308, f"{w.www} to redirect")
        assert low(moved).get("location") == f"https://{w.apex}/x?y=1", moved
        # app.<zone> isn't the zone's apex or its www name: refused in plain words, and nothing changes.
        if getattr(w, "server_host", None):
            status, answer = api(gitberth, w.token, "set_domain_redirect", {"app": w.server.key, "hostname": w.server_host, "on": True})
            assert status == 409 and "no other name to redirect" in str(answer), (status, answer)
            assert not cloudflare.rules_for(f"www.{w.server_host}")


class TestRefusedRules:
    """nginx refuses one app's rules: only that app is left out, and it says so; the others keep theirs."""

    @pytest.fixture(scope="class")
    def refused(self, world, gitberth, cloudflare):
        w = world
        w.since = int(time.time()) - 5
        repo = w.github.create_repo(unique("vrbad"), files={"marker.txt": "vercel routing refused", "vercel.json": json.dumps(BAD_VERCEL, indent=2)})
        w.bad = w.made.track(gitberth.create_git_app(w.page, repo.url))
        gitberth.wait_deploy(w.bad.id, timeout=420)
        w.bad_host = f"bad.{w.zone}"
        add_domain(gitberth, w.page, w.bad, w.bad_host)
        cloudflare.wait_runs()
        w.bad_card = card_text(gitberth, w.page, w.bad, "vercel.json's rules are left out")
        return w

    def test_only_that_app_is_left_out_and_the_others_and_the_redirect_keep_theirs(self, refused, cloudflare):
        w = refused
        # Its domain goes straight to the app: no route to the edge, none of its rules.
        rule = next(r for r in cloudflare.rules_for(w.bad_host) if not r.get("path"))
        assert rule["service"] != f"http://127.0.0.1:{edge_port()}", rule
        bad = visit_until(cloudflare, f"https://{w.bad_host}/", lambda r: r.get("status") == 200, "the refused app's domain to answer")
        assert "gbe2e-testapp" in bad["body"] and "x-gitberth-bad" not in low(bad), bad
        # Every other app keeps its rules at the edge, and the www redirect still answers.
        if getattr(w, "server_host", None):
            assert low(cloudflare.visit(f"https://{w.server_host}/")).get("x-gitberth-edge") == "yes"
        if getattr(w, "compose_host", None):
            assert low(cloudflare.visit(f"https://{w.compose_host}/")).get("x-gitberth-compose") == "yes"
        if getattr(w, "token", None):
            assert cloudflare.visit(f"https://www.{w.zone}/")["status"] == 308

    def test_its_card_its_deploy_log_and_gitberths_log_say_so(self, refused, gitberth):
        w = refused
        assert f"nginx refused the redirects, rewrites and headers in {w.bad.name}'s vercel.json: pcre2_compile() failed" in w.bad_card, w.bad_card
        assert "lookbehind" in w.bad_card and "The other apps keep theirs." in w.bad_card, w.bad_card
        assert "straight to the app: nginx refused its vercel.json rules" in w.bad_card, w.bad_card
        assert f"nginx refused the vercel.json rules of {w.bad.name}:" in gitberth.logs(since=w.since), gitberth.logs(since=w.since)[-3000:]
        deployment = gitberth.deploy(w.page, w.bad)
        gitberth.wait_deploy(w.bad.id, after=deployment - 1, timeout=420)
        log = gitberth.deploy_log(deployment)
        assert f"warning: nginx refused the routing rules in {w.bad.name}'s vercel.json: pcre2_compile() failed" in log, log[-3000:]

    def test_the_tool_turns_the_redirect_off(self, refused, gitberth, cloudflare):
        w = refused
        if not getattr(w, "token", None):
            pytest.skip("the redirect was turned on over the API by TestRedirectOverTheApi")
        status, answer = api(gitberth, w.token, "set_domain_redirect", {"app": w.site.key, "hostname": w.zone, "on": False})
        assert (status, answer["message"]) == (200, f"www.{w.zone} doesn't redirect to {w.zone} any more."), answer
        until(lambda: not cloudflare.rules_for(f"www.{w.zone}"), 30, "the www route to go", seen=lambda: cloudflare.rules_for(f"www.{w.zone}"))
        # The token goes too.
        gitberth.open(w.page, "/settings#agents")
        row = w.page.locator("#agents").locator(".gb-token").filter(has=w.page.locator("strong", has_text=re.compile(f"^{re.escape(w.token_name)}$")))
        row.get_by_role("button", name=f"Revoke the token {w.token_name}").click()
        gitberth.confirm(w.page, "Revoke")
        gitberth.snackbar(w.page, re.escape(f"Token {w.token_name} is revoked."))


def remove_domain(gitberth, page, app, host):
    """The Domains card's Remove for the host, answered."""
    gitberth.open(page, f"/apps/{app.key}/network")
    card = page.locator(CARD)
    card.get_by_role("button", name=f"Remove {host}", exact=True).click()
    gitberth.confirm(page, "Remove")
    until(lambda: not [d for d in gitberth.db.domains(app.id) if d["Hostname"] == host], 60, f"{host} to be removed",
          seen=lambda: gitberth.db.domains(app.id))


def test_the_edge_stays_while_a_domain_goes_through_it_and_goes_with_the_last(world, gitberth, cloudflare):
    w = world
    # The static site's apex domain (the www redirect's; added here when those scenarios didn't run). Its site has no
    # rules for the edge, yet its domain goes through it, as every app's does.
    if not any(d["Hostname"] == w.zone for d in gitberth.db.domains(w.site.id)):
        add_domain(gitberth, w.page, w.site, w.zone)
    for app in [getattr(w, name) for name in ("bad", "compose", "server") if getattr(w, name, None)]:
        if gitberth.db.app(app.slug) is not None:
            gitberth.wait_idle(app.id, timeout=300)
            gitberth.delete_app(w.page, app)
    # No app with rules is left, and the edge stays: the site's domain goes through it, and answers with the site.
    wait_through_edge(cloudflare, w.zone)
    home = visit_until(cloudflare, f"https://{w.zone}/", lambda r: r.get("status") == 200 and sent_to_edge(r), "the site's domain to answer through the edge")
    assert "vr home" in home["body"] and low(home).get("x-gitberth-test") == "static", home
    stays(lambda: (edge_inspect() or {}).get("State", {}).get("Running"), 5, "Gitberth's edge to keep running")
    # With that last domain removed, nothing goes through the edge any more, and it goes.
    remove_domain(gitberth, w.page, w.site, w.zone)
    until(lambda: not cloudflare.rules_for(w.zone), 60, f"{w.zone}'s route to go", seen=lambda: cloudflare.rules_for(w.zone))
    until(lambda: edge_inspect() is None, 90, "Gitberth's edge to go",
          seen=lambda: docker("ps", "-a", "--filter", f"name={EDGE}", "--format", "{{.Names}} {{.Status}}"))
    gitberth.wait_idle(w.site.id, timeout=300)
    gitberth.delete_app(w.page, w.site)
