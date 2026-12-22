"""Scenario 75: more than one person, with roles (G2).

The Owner (admin) has a Git app with a secret variable. In Settings › Users the Owner invites a Developer and a Viewer;
each opens their one-time link in a browser of their own, picks a user name and password, and is signed in.
- The Developer deploys the app from its page (the deploy is theirs in the audit log), but Settings says plainly that
  Developers can't change Gitberth's own settings, and the sidebar has no Settings.
- The Viewer sees the app, but its Deploy button is greyed out with the reason, it has no Environment or Settings tab, and
  a token of theirs (Read only, from their account page) can't read the secret's value or deploy over the API.
- A used invitation link takes no one else.
- The Owner removes the Developer: their open page goes to the sign-in page, and their token is refused.

Left to the unit tests (UsersTests, RightsTests): the migration of the admin, every role's rights and every page, endpoint
and tool's act, reset links, expiry, the last Owner, the throttle per user name, and the command line's reset.
"""
import json
import re
from types import SimpleNamespace
from urllib.parse import urlsplit

import pytest

from e2e import audit
from e2e.net import call
from e2e.wait import until
from test_02_pull_request_previews import new_app, own_apps, unique

PASSWORD = "a-long-enough-password-75"


def api(gitberth, token, method, path, body=None):
    status, _, text = call(method, gitberth.url(path), body=body, headers={"Authorization": f"Bearer {token}"}, timeout=60)
    try:
        return status, json.loads(text)
    except ValueError:
        return status, text


def invite(gitberth, page, role, note):
    """Settings › Users › Invite someone: the one-time link it shows."""
    gitberth.open(page, "/settings#users")
    form = page.locator("#users-invite")
    form.wait_for()
    form.get_by_role("radio", name=role, exact=True).click()
    form.locator("#users-note").fill(note)
    # The page may still show the link made before (the same page, opened again at its own address): wait for a new one.
    shown = page.locator("#users-made code")
    before = set(shown.all_inner_texts())
    form.get_by_role("button", name="Create invitation link").click()
    until(lambda: shown.count() > 0 and shown.first.inner_text().strip() not in before, 30, "the new invitation link",
          seen=lambda: shown.all_inner_texts())
    text = shown.first.inner_text().strip()
    assert re.fullmatch(r"https?://[^/]+/invite/[A-Za-z0-9_-]{43}", text), text
    return text


def join(gitberth, link, user):
    """Opens an invitation link in a browser of its own, picks the user name and password: signed in, on the dashboard."""
    page = gitberth.new_page(signed_in=False)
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


def own_token(gitberth, page, name, access):
    """Your account › AI agents and API › Create a token. Returns the token."""
    gitberth.open(page, "/account#agents")
    section = page.locator("#agents")
    section.wait_for()
    section.locator("#token-name").fill(name)
    section.locator(".gb-seg[aria-label='Access'] .gb-seg-btn", has_text=access).click()
    button = section.get_by_role("button", name="Create token")
    until(button.is_enabled, 10, "Create token to take the name")
    button.click()
    token = section.locator(".gb-agent-token code").inner_text().strip()
    assert re.fullmatch(r"gbt_[A-Za-z0-9_-]{43}", token), token
    return token


@pytest.fixture(scope="module")
def world(gitberth, github, standins):
    with own_apps(gitberth, standins, "users") as (owner, made):
        _, app, _ = new_app(owner, gitberth, github, made.track, unique("people"))
        w = SimpleNamespace(owner=owner, app=app, pages=[], first=audit.last_id())
        # A secret variable, set by the Owner with a token of their own (made on their account page), saved for the next deploy.
        status, said = api(gitberth, own_token(gitberth, owner, unique("own"), "Admin"), "POST", "/api/v1/tools/set_env_vars",
                           {"app": app.key, "set": [{"name": "STRIPE_SECRET_KEY", "value": "sk_live_e2e_hidden", "secret": True}], "next_deploy": True})
        assert status == 200, said
        w.dev_name, w.viewer_name = unique("dana"), unique("vic")
        dev_link = invite(gitberth, owner, "Developer", f"{w.dev_name}@example.com")
        viewer_link = invite(gitberth, owner, "Viewer", f"{w.viewer_name}@example.com")
        w.dev = join(gitberth, dev_link, w.dev_name)
        w.viewer = join(gitberth, viewer_link, w.viewer_name)
        w.dev_link = dev_link
        w.pages += [w.dev, w.viewer]
        try:
            yield w
        finally:
            for p in w.pages:
                p.context.close()


def test_each_joins_through_their_link_once(gitberth, world):
    rows = {u["UserName"]: u["Role"] for u in gitberth.db.query("SELECT UserName, Role FROM Users")}
    assert rows[world.dev_name] == "Developer" and rows[world.viewer_name] == "Viewer" and rows["admin"] == "Owner", rows
    # The account menu says who they are.
    for page, name, role in ((world.dev, world.dev_name, "Developer"), (world.viewer, world.viewer_name, "Viewer")):
        page.locator("button.gb-avatar").click()
        who = page.locator("#account-menu-who")
        who.wait_for()
        assert name in who.inner_text() and role in who.inner_text(), who.inner_text()
        page.keyboard.press("Escape")
    # A used link takes no one else.
    other = gitberth.new_page(signed_in=False)
    world.pages.append(other)
    other.goto(world.dev_link)
    other.locator("#invite-gone").wait_for()
    assert "used already" in other.locator("#invite-gone").inner_text()
    joined = audit.since(world.first, "action = 'auth.user.joined' AND target = ?", world.dev_name)
    assert joined and joined[0]["actor"] == world.dev_name, joined


def test_the_developer_deploys_but_cant_open_settings(gitberth, world):
    deployment = gitberth.deploy(world.dev, world.app)
    done = gitberth.wait_deploy(world.app.id, after=deployment - 1, timeout=300)
    assert done["Id"] == deployment, done
    assert done["RequestedBy"].endswith(f"|{world.dev_name}"), done["RequestedBy"]
    gitberth.open(world.dev, "/settings")
    refused = world.dev.locator("#no-access")
    refused.wait_for()
    assert "Developers can't change Gitberth's own settings." in refused.inner_text(), refused.inner_text()
    until(lambda: world.dev.locator(".gb-side a[href='settings']").count() == 0, 15, "the sidebar to have no Settings for a Developer")
    assert world.dev.locator(".gb-side a[href='account']").count() >= 1
    # The deploy is theirs in the audit log.
    started = audit.since(world.first, "action LIKE 'app.deploy.%' AND actor = ?", world.dev_name)
    assert started, audit.since(world.first, "action LIKE 'app.deploy.%'")


def test_the_viewer_cant_deploy_or_see_secrets(gitberth, world):
    page = world.viewer
    gitberth.open(page, f"/apps/{world.app.key}")
    deploy = page.locator(".gb-hero-actions").get_by_role("button", name="Deploy")
    deploy.wait_for()
    assert deploy.is_disabled()
    assert "Viewers can't deploy" in (deploy.get_attribute("data-tip-text") or "")
    tabs = page.locator("nav.gb-tabbar").first
    tabs.wait_for()
    # (Environments, the staging environments' tab, isn't the variables' Environment tab.)
    names = [t.strip() for t in tabs.inner_text().splitlines() if t.strip()]
    assert not {"Environment", "Settings", "Terminal", "Files"} & set(names), names
    gitberth.open(page, f"/apps/{world.app.key}/environment")
    assert page.locator("text=sk_live_e2e_hidden").count() == 0
    assert "sk_live_e2e_hidden" not in page.content()
    # Their token reads only: no secret values, no deploys.
    token = own_token(gitberth, page, unique("vic"), "Read")
    status, said = api(gitberth, token, "GET", f"/api/v1/apps/{world.app.key}/env?secrets=true")
    assert status == 403, said
    status, said = api(gitberth, token, "GET", f"/api/v1/apps/{world.app.key}/env")
    assert status == 200 and "sk_live_e2e_hidden" not in json.dumps(said), said
    status, said = api(gitberth, token, "POST", "/api/v1/tools/deploy_app", {"app": world.app.key})
    assert status == 403, said
    gitberth.open(page, "/settings")
    page.locator("#no-access").wait_for()


def test_removing_the_developer_signs_them_out_and_ends_their_token(gitberth, world):
    token = own_token(gitberth, world.dev, unique("dana"), "Operate")
    assert api(gitberth, token, "GET", "/api/v1/whoami")[0] == 200
    owner = world.owner
    gitberth.open(owner, "/settings#users")
    row = owner.locator(f"[data-user='{world.dev_name}']")
    row.get_by_role("button", name=f"Remove {world.dev_name}").click()
    owner.locator(".mud-dialog").get_by_role("button", name="Remove").click()
    gitberth.snackbar(owner, re.escape(f"{world.dev_name} is removed."))
    # Their open page goes to the sign-in page (within the circuit's 15-second check), and their token is refused.
    world.dev.wait_for_url(lambda u: urlsplit(u).path == "/login", timeout=60_000)
    assert api(gitberth, token, "GET", "/api/v1/whoami")[0] == 401
    assert gitberth.db.query("SELECT COUNT(*) AS n FROM Users WHERE UserName = ?", world.dev_name)[0]["n"] == 0
    assert audit.since(world.first, "action = 'auth.user.removed' AND target = ?", world.dev_name)
