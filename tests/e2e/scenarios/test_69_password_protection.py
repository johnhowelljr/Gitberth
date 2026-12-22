"""Scenario 69: password protection at Gitberth's edge, share links and a bypass secret (D1).

- A server app (tests/e2e/apps/edge) with a domain. On its Network tab's Protection card: Password, Production only, a
  password, Save protection. Its domain goes through the edge at once, and a visitor without the cookie gets the
  password page (401) at the domain itself, with the app's name.
- A wrong password is refused, and the tenth from one address in 15 minutes stops that address's tries (429), even with
  the right password; another address's right password gets the cookie (303), and the cookie keeps it in.
- A share link (make_share_link over the HTTP API) gets a fresh browser in: the cookie, and the same address without the
  token. Revoked, its cookie stops passing.
- The bypass secret in x-vercel-protection-bypass gets a script in; with x-vercel-set-bypass-cookie: true it gets the
  cookie too. The app sees neither the password's cookie nor the secret (the security review of 2026-12-21).
- Previews only (set_app_protection) leaves production open again.

Left to the unit tests (PasswordProtectionTests): the cookie's signature, end and version, the throttle's window, the
page's words, the gate in the edge's configuration for each scope (previews too), the plan that holds a protected domain
back when the edge can't guard it, the site of files' password and the service's rules.
"""
import json
import re
import urllib.parse
from types import SimpleNamespace

import pytest

from e2e.edge import edge_config, wait_through_edge
from e2e.net import call
from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique
from test_12_commit_statuses import add_domain, domains_turned_on
from test_29_mcp import make_token

CARD = "#gb-protection"
PASSWORD = "lantern-works-42"
BROWSER = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36"


def low(result):
    return {k.lower(): v for k, v in (result.get("headers") or {}).items()}


def visit(cloudflare, url, cookie=None, client_ip="198.51.100.20", **kwargs):
    headers = {"User-Agent": BROWSER, "Accept": "text/html"}
    if cookie:
        headers["Cookie"] = cookie
    headers.update(kwargs.pop("headers", {}) or {})
    return cloudflare.visit(url, headers=headers, client_ip=client_ip, **kwargs)


def post_password(cloudflare, host, password, client_ip, next_path="/"):
    body = urllib.parse.urlencode({"password": password, "next": next_path})
    return visit(cloudflare, f"https://{host}/_gitberth/protection", method="POST", body=body, client_ip=client_ip,
                 headers={"Content-Type": "application/x-www-form-urlencoded", "Origin": f"https://{host}"})


def cookie_of(result):
    """The protection cookie a Set-Cookie header gave, as a Cookie header's value; None when there's none."""
    set_cookie = low(result).get("set-cookie") or ""
    found = re.match(r"(_gitberth_protection=[^;]+)", set_cookie)
    return found.group(1) if found else None


def api(gitberth, token, tool, args):
    status, _, text = call("POST", gitberth.url(f"/api/v1/tools/{tool}"), body=args, headers={"Authorization": f"Bearer {token}"}, timeout=120)
    try:
        return status, json.loads(text)
    except ValueError:
        return status, text


@pytest.fixture(scope="module")
def world(gitberth, github, cloudflare, standins):
    zone = f"{unique('pp')}.test"
    cloudflare.zone(zone)
    with domains_turned_on(gitberth, gitberth.new_page, cloudflare):
        with own_apps(gitberth, standins, "password-protection") as (page, made):
            app = made.track(gitberth.create_git_app(page, github.create_repo(unique("ppapp"), template="edge").url))
            gitberth.wait_deploy(app.id, timeout=420)
            w = SimpleNamespace(page=page, zone=zone, app=app, host=f"app.{zone}")
            add_domain(gitberth, page, app, w.host)
            w.token, _ = make_token(gitberth, page, unique("pp"), "Admin")
            yield w


def test_the_card_turns_the_password_on_and_a_visitor_gets_the_page(world, gitberth, cloudflare):
    w = world
    gitberth.open(w.page, f"/apps/{w.app.key}/network")
    card = w.page.locator(CARD)
    card.wait_for()
    card.get_by_role("radio", name="Password").click()
    card.get_by_role("radio", name="Production only").click()
    card.locator("#protection-password").fill(PASSWORD)
    card.get_by_role("button", name="Save protection").click()
    gitberth.snackbar(w.page, re.escape("Saved: Gitberth's edge asks visitors for the password."))
    # Its domain goes through the edge at once, with the gate in front of it.
    wait_through_edge(cloudflare, w.host)
    until(lambda: f"server_name {w.host};" in edge_config() and "auth_request /.gitberth-check;" in edge_config(), 60,
          "the edge's gate for the domain", interval=1)
    page = until(lambda: (lambda r: r if r.get("status") == 401 else None)(visit(cloudflare, f"https://{w.host}/about?x=1")), 60,
                 "the domain to answer the password page", interval=1, seen=lambda: visit(cloudflare, f"https://{w.host}/about?x=1"))
    assert "Enter its password to continue." in page["body"], page
    assert re.search(r"<h1>[^<]+</h1>", page["body"]), page
    assert 'name="next" value="/about?x=1"' in page["body"], page
    assert "no-store" in low(page).get("cache-control", ""), page
    # Share links and the bypass appear once it's saved.
    until(lambda: card.locator("#gb-share-links").count() == 1 and card.locator("#gb-bypass").count() == 1, 20, "the card's share links and bypass")


def test_a_wrong_password_is_refused_then_throttled_and_the_right_one_keeps_you_in(world, cloudflare):
    w = world
    wrong = post_password(cloudflare, w.host, "not-the-password", client_ip="198.51.100.31")
    assert wrong["status"] == 401, wrong
    assert "That isn&#39;t the password. Try again." in wrong["body"], wrong
    for _ in range(8):
        assert post_password(cloudflare, w.host, "still-wrong", client_ip="198.51.100.31")["status"] == 401
    tenth = post_password(cloudflare, w.host, "still-wrong", client_ip="198.51.100.31")
    assert tenth["status"] == 429, tenth
    assert "Too many wrong passwords from your address. Wait 15 minutes, then try again." in tenth["body"], tenth
    # Even the right password isn't tried from that address now.
    assert post_password(cloudflare, w.host, PASSWORD, client_ip="198.51.100.31")["status"] == 429
    # Another address: the right password gets the cookie and goes on to the page it asked for.
    right = post_password(cloudflare, w.host, PASSWORD, client_ip="198.51.100.32", next_path="/about")
    assert right["status"] == 303, right
    assert low(right).get("location") == "/about", right
    set_cookie = low(right).get("set-cookie", "")
    assert "HttpOnly" in set_cookie and "SameSite=Lax" in set_cookie and "Secure" in set_cookie, set_cookie
    cookie = cookie_of(right)
    inside = visit(cloudflare, f"https://{w.host}/about", cookie=cookie)
    assert inside["status"] == 200 and "edge /about" in inside["body"], inside
    # And it stays in: the next request too.
    assert visit(cloudflare, f"https://{w.host}/", cookie=cookie)["status"] == 200
    # The app never sees the password's cookie (its code could send it on), only its own cookies.
    seen = visit(cloudflare, f"https://{w.host}/headers", cookie=f"theme=dark; {cookie}; lang=en")
    assert seen["status"] == 200 and json.loads(seen["body"]).get("cookie") == "theme=dark; lang=en", seen


def test_a_share_link_lets_a_fresh_browser_in_until_its_revoked(world, gitberth, cloudflare):
    w = world
    status, made = api(gitberth, w.token, "make_share_link", {"app": w.app.key, "days": 1})
    assert status == 200, made
    assert made["url"].startswith(f"https://{w.host}/?_vercel_share="), made
    opened = visit(cloudflare, made["url"] + "&ref=mail")
    assert opened["status"] == 302, opened
    assert low(opened).get("location") == "/?ref=mail", opened
    cookie = cookie_of(opened)
    assert cookie, opened
    assert visit(cloudflare, f"https://{w.host}/", cookie=cookie)["status"] == 200
    status, seen = api(gitberth, w.token, "get_app_protection", {"app": w.app.key})
    assert status == 200 and seen["mode"] == "password" and seen["applies"] == "production", seen
    link = next(l for l in seen["share_links"] if l["alive"])
    assert link["uses"] == 1 and link["last_used"], seen
    assert "url" not in json.dumps(seen) and PASSWORD not in json.dumps(seen), seen
    status, _ = api(gitberth, w.token, "revoke_share_link", {"app": w.app.key, "link": link["id"]})
    assert status == 200
    # The edge keeps a check's answer 10 seconds: then the link's cookie no longer passes.
    until(lambda: visit(cloudflare, f"https://{w.host}/", cookie=cookie)["status"] == 401, 30, "the revoked link's cookie to stop passing", interval=2)
    assert visit(cloudflare, made["url"])["status"] == 401


def test_the_bypass_header_gets_a_script_in(world, gitberth, cloudflare):
    w = world
    status, made = api(gitberth, w.token, "make_bypass_secret", {"app": w.app.key})
    assert status == 200, made
    secret = made["secret"]
    assert visit(cloudflare, f"https://{w.host}/headers")["status"] == 401
    through = visit(cloudflare, f"https://{w.host}/headers", headers={"x-vercel-protection-bypass": secret})
    assert through["status"] == 200, through
    assert cookie_of(through) is None, through
    # The app never sees the secret.
    assert "x-vercel-protection-bypass" not in json.loads(through["body"]), through
    own = visit(cloudflare, f"https://{w.host}/", headers={"x-gitberth-protection-bypass": secret})
    assert own["status"] == 200, own
    with_cookie = visit(cloudflare, f"https://{w.host}/", headers={"x-vercel-protection-bypass": secret, "x-vercel-set-bypass-cookie": "true"})
    assert with_cookie["status"] == 200, with_cookie
    cookie = cookie_of(with_cookie)
    assert cookie, with_cookie
    assert visit(cloudflare, f"https://{w.host}/about", cookie=cookie)["status"] == 200
    assert visit(cloudflare, f"https://{w.host}/", headers={"x-vercel-protection-bypass": secret + "x"})["status"] == 401


def test_previews_only_leaves_production_open(world, gitberth, cloudflare):
    w = world
    status, set_to = api(gitberth, w.token, "set_app_protection", {"app": w.app.key, "mode": "password", "applies": "previews"})
    assert status == 200, set_to
    assert set_to["protection"]["applies"] == "previews", set_to
    until(lambda: visit(cloudflare, f"https://{w.host}/")["status"] == 200, 60, "production to answer without the password", interval=2,
          seen=lambda: visit(cloudflare, f"https://{w.host}/"))
    assert "auth_request" not in edge_config()
