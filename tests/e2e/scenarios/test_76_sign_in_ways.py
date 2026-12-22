"""Scenario 76: ways to sign in besides a password (G3).

The Owner invites a Developer, who joins through the link and turns two-step sign-in on from their account page: the QR
code's key (as the page also shows it to type) gives the first code, computed here as an authenticator app does (RFC 6238),
and ten recovery codes are shown once.
- In a fresh browser the password alone doesn't sign them in: a wrong code is refused, the right one (of the next 30
  seconds) signs them in, and the audit log says how.
- A recovery code signs them in once (the account page says how many are left), and never again.
- The Owner sets up Sign in with GitHub in Settings › Sign-in, with the GitHub stand-in's OAuth app. A GitHub account
  nobody linked signs no one in (and makes no user); the link's address with the sign-in's cookie alone (what an app on
  another port of the host gets) starts nothing; the Developer links theirs with the Link button on their account page;
  signing in with it then asks for their code (two-step is on), and lands them in.

The browsers here take the rig's test CA, which github.com's stand-in answers with: Playwright's Chromium doesn't read the
runner's SSL_CERT_FILE, so their contexts ignore certificate errors (Gitberth itself checks the stand-in's certificate).

Left to the unit tests (SignInWaysTests): RFC 6238's vectors, the time window, codes reused, the lock-out, requiring it of
everyone, resets, passkeys (no browser here offers one over plain http), Google, the state and PKCE rules.
"""
import base64
import hashlib
import hmac
import re
import struct
import time
from types import SimpleNamespace
from urllib.parse import urlsplit

import pytest

from e2e import audit
from e2e.wait import until
from test_02_pull_request_previews import unique
from test_75_users import PASSWORD, invite

CLIENT_ID = "Iv1.e2e76signin"
CLIENT_SECRET = "e2e76-client-secret-0123456789"


def totp(key, step=None):
    """The six digits an authenticator app shows for a base32 key, for a 30-second step (now's by default)."""
    k = base64.b32decode(key + "=" * (-len(key) % 8))
    counter = int(time.time() // 30) if step is None else step
    mac = hmac.new(k, struct.pack(">Q", counter), hashlib.sha1).digest()
    offset = mac[-1] & 0x0F
    return f"{(struct.unpack('>I', mac[offset:offset + 4])[0] & 0x7FFFFFFF) % 1_000_000:06d}"


def next_step(after):
    """Waits for a 30-second step later than the one given (a code is taken once per step), and returns it."""
    until(lambda: int(time.time() // 30) > after, 35, "the authenticator's next code")
    return int(time.time() // 30)


def browser(gitberth, world=None):
    """A page in a browser context of its own, not signed in, that takes the rig's test CA (github.com is the stand-in)."""
    context = gitberth.browser.new_context(viewport={"width": 1440, "height": 1000}, color_scheme="dark", ignore_https_errors=True)
    context.set_default_timeout(30_000)
    page = context.new_page()
    if world is not None:
        world.pages.append(page)
    return page


def join(gitberth, link, user):
    """Opens an invitation link in a browser of its own, picks the user name and password: signed in, on the dashboard."""
    page = browser(gitberth)
    page.goto(link)
    page.locator("#invite-role").wait_for()
    page.fill("#invite-user", user)
    page.fill("#invite-password", PASSWORD)
    page.fill("#invite-again", PASSWORD)
    with page.expect_navigation(timeout=30_000):
        page.click("#invite-go")
    page.wait_for_url(lambda u: not urlsplit(u).path.startswith("/invite"), timeout=30_000)
    gitberth.wait_ready(page)
    return page


def password_step(gitberth, page, user):
    page.goto(gitberth.url("/login"))
    page.fill("#username", user)
    page.fill("#password", PASSWORD)
    with page.expect_navigation(timeout=30_000):
        page.click("button[type=submit]")


def code_step(page, code):
    page.locator("#code").wait_for()
    page.fill("#code", code)
    with page.expect_navigation(timeout=30_000):
        page.click("#code-go")


def signed_in(gitberth, page):
    """The sign-in went on (past the hand-off on /login) to a page of the app."""
    until(lambda: urlsplit(page.url).path != "/login", 30, "the sign-in to go on",
          seen=lambda: (page.url, page.locator(".gb-auth-error").all_inner_texts()))
    gitberth.wait_ready(page)


def logged(world, where, *params):
    """The audit log's entries since the scenario began that match, once Gitberth has written them (it writes in batches)."""
    found = []
    until(lambda: found.extend(audit.since(world.first, where, *params)) or found, 20, f"the audit log to have {where}",
          seen=lambda: [(e["action"], e["summary"]) for e in audit.since(world.first)][-8:])
    return found


@pytest.fixture(scope="module")
def world(gitberth, github):
    owner = gitberth.new_page()
    gitberth.open(owner, "/")
    name = unique("tess")
    link = invite(gitberth, owner, "Developer", f"{name}@example.com")
    page = join(gitberth, link, name)
    w = SimpleNamespace(owner=owner, name=name, page=page, pages=[owner, page], first=audit.last_id())
    try:
        yield w
    finally:
        github.oauth_browser(None)
        for p in w.pages:
            p.context.close()


def test_two_step_sign_in_asks_for_a_code_after_the_password(gitberth, world):
    page = world.page
    gitberth.open(page, "/account#two-step")
    section = page.locator("#two-step")
    section.wait_for()
    assert section.locator("#two-step-state").inner_text().strip() == "Off"
    section.get_by_role("button", name="Set up two-step sign-in").click()
    page.locator("#two-step-setup .gb-qr svg").wait_for()
    key = page.locator("#two-step-setup .gb-copy code").inner_text().replace(" ", "").strip()
    assert re.fullmatch(r"[A-Z2-7]{32}", key), key
    page.fill("#two-step-confirm", totp(key))
    world.turned_on_step = int(time.time() // 30)
    section.get_by_role("button", name="Turn on").click()
    codes = page.locator("#recovery-codes li")
    until(lambda: codes.count() == 10, 30, "ten recovery codes", seen=lambda: gitberth.banners(page))
    world.recovery = [c.strip() for c in codes.all_inner_texts()]
    world.key = key
    assert all(re.fullmatch(r"[a-z2-9]{5}-[a-z2-9]{5}", c) for c in world.recovery), world.recovery
    until(lambda: section.locator("#two-step-state").inner_text().strip() == "On", 15, "the section to say On")
    row = gitberth.db.one("SELECT TwoStepSince, TwoStepSecret FROM Users WHERE UserName = ?", world.name)
    assert row["TwoStepSince"] and key not in (row["TwoStepSecret"] or ""), "the key is kept encrypted"
    assert gitberth.db.one("SELECT COUNT(*) AS n FROM UserRecoveryCodes c JOIN Users u ON u.Id = c.UserId WHERE u.UserName = ?", world.name)["n"] == 10

    fresh = browser(gitberth, world)
    password_step(gitberth, fresh, world.name)
    fresh.locator("#code").wait_for()
    assert world.name in fresh.locator(".gb-auth-sub").inner_text()
    # A wrong code is refused, and the page asks again.
    step = int(time.time() // 30)
    wrong = next(c for c in ("000000", "111111", "222222") if c not in {totp(key, s) for s in (step - 1, step, step + 1)})
    code_step(fresh, wrong)
    error = fresh.locator(".gb-auth-error")
    error.wait_for()
    assert "isn't right" in error.inner_text(), error.inner_text()
    # The right code of a step after the one that turned it on (a code is taken once) signs them in.
    world.last_step = next_step(world.turned_on_step)
    code_step(fresh, totp(key, world.last_step))
    signed_in(gitberth, fresh)
    logged(world, "action = 'auth.signin.succeeded' AND target = ? AND summary LIKE '%a code from their app%'", world.name)
    logged(world, "action = 'auth.twostep.on' AND target = ?", world.name)
    logged(world, "action = 'auth.signin.failed' AND target = ? AND summary LIKE '%second step%'", world.name)


def test_a_recovery_code_signs_in_once(gitberth, world):
    first = browser(gitberth, world)
    password_step(gitberth, first, world.name)
    code_step(first, world.recovery[0].upper())
    signed_in(gitberth, first)
    assert gitberth.path_of(first) == "/account", first.url
    banner = first.locator(".gb-banner", has_text="recovery code")
    banner.wait_for()
    assert "9 left" in banner.inner_text(), banner.inner_text()

    again = browser(gitberth, world)
    password_step(gitberth, again, world.name)
    code_step(again, world.recovery[0])
    error = again.locator(".gb-auth-error")
    error.wait_for()
    assert "used already" in error.inner_text(), error.inner_text()
    assert gitberth.path_of(again) == "/login"
    used = logged(world, "action = 'auth.recovery.used' AND target = ?", world.name)
    assert len(used) == 1 and "9 left" in used[0]["summary"], used


def test_github_signs_in_its_linked_user_only(gitberth, github, standins, world):
    callback = gitberth.url("/signin/github/callback")
    github.oauth_app(CLIENT_ID, CLIENT_SECRET, callback)
    owner = world.owner
    gitberth.open(owner, "/settings#signin")
    box = owner.locator("#signin-github")
    box.wait_for()
    assert callback in box.locator(".gb-copy code").first.inner_text()
    owner.fill("#signin-github-id", CLIENT_ID)
    owner.fill("#signin-github-secret", CLIENT_SECRET)
    box.get_by_role("button", name=re.compile("Save")).click()
    until(lambda: box.locator("#signin-github-state").inner_text().strip() == "On", 30, "Sign in with GitHub to be on",
          seen=lambda: gitberth.banners(owner))
    assert gitberth.db.setting("signin.github.clientSecret") not in (None, CLIENT_SECRET), "the secret is kept encrypted"
    users_before = gitberth.db.one("SELECT COUNT(*) AS n FROM Users")["n"]

    # A GitHub account nobody linked signs no one in, and makes no one.
    github.oauth_browser(unique("stranger"))
    stranger = browser(gitberth, world)
    stranger.goto(gitberth.url("/login"))
    stranger.click("#signin-github")
    error = stranger.locator("#login-error")
    until(lambda: error.count() > 0, 30, "the sign-in page to say the account isn't linked", seen=lambda: stranger.url)
    assert "isn't linked to anyone here" in error.inner_text(), error.inner_text()
    assert gitberth.db.one("SELECT COUNT(*) AS n FROM Users")["n"] == users_before

    # The Developer links their own GitHub account on their account page.
    login = unique("tess-gh")
    github.oauth_browser(login)
    page = world.page
    # A page of its own first: the account page is open at #two-step already, and a new hash alone wouldn't load it again.
    gitberth.open(page, "/")
    gitberth.open(page, "/account#linked")
    row = page.locator("#linked-list [data-provider=github]")
    until(lambda: row.count() > 0, 30, "the account page's GitHub row",
          seen=lambda: (page.url, page.locator("#linked").all_inner_texts() if page.locator("#linked").count() else page.locator("body").inner_text()[:600]))
    since = standins.seq()
    # A link starts only with a one-time ticket from this page's live connection: the address alone, with the sign-in's
    # cookie (what an app on another port of this host gets), starts nothing.
    copied = page.context.request.get(gitberth.url("/signin/github?link=1"), max_redirects=0)
    assert copied.status == 302 and copied.headers["location"].startswith("/account?link=ticket"), (copied.status, copied.headers)
    link_control = row.get_by_role("button", name=re.compile("^Link"))
    # The button asks Gitberth for the ticket first, then the page goes on to GitHub: that navigation starts after the click
    # returns, so it's waited for through Playwright (page.url alone isn't updated while nothing calls into it).
    link_control.click()
    try:
        page.wait_for_url(lambda u: "link=linked" in u, timeout=30_000)
    except Exception as e:
        page.screenshot(path="/out/linking.png")
        calls = [(c.get("method"), c.get("host"), c.get("path"), c.get("status")) for c in standins.calls(since)][-6:]
        raise AssertionError(f"The account page didn't say it's linked: {page.url}, {calls}") from e
    gitberth.wait_ready(page)
    until(lambda: f"Linked: {login}" in page.locator("#linked-list [data-provider=github]").inner_text(), 30, "the GitHub row to say it's linked")
    linked = gitberth.db.query("SELECT l.Provider, l.Name FROM UserLogins l JOIN Users u ON u.Id = l.UserId WHERE u.UserName = ?", world.name)
    assert linked == [{"Provider": "github", "Name": login}], linked

    # Signing in with it: two-step is on, so the code comes next, then they're in.
    other = browser(gitberth, world)
    other.goto(gitberth.url("/login"))
    other.click("#signin-github")
    until(lambda: other.locator("#code").count() > 0, 30, "the code step after GitHub", seen=lambda: other.url)
    assert world.name in other.locator(".gb-auth-sub").inner_text()
    code_step(other, totp(world.key, next_step(world.last_step)))
    signed_in(gitberth, other)
    other.locator("button.gb-avatar").click()
    who = other.locator("#account-menu-who")
    who.wait_for()
    assert world.name in who.inner_text(), who.inner_text()
    logged(world, "action = 'auth.account.linked' AND target = ?", world.name)
    logged(world, "action = 'auth.signin.succeeded' AND target = ? AND summary LIKE '%with GitHub and a code%'", world.name)
    logged(world, "action = 'auth.signin.failed' AND summary LIKE '%with GitHub%isn''t linked%'")
