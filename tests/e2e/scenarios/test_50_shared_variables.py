"""Scenario 50: shared variables, and Telegram, Gotify and Pushover notifications (B6).

- Settings › Notifications takes Telegram (a bot's token and a chat), Gotify (a real server in the rig, with an
  application's token) and Pushover (a user key and an API token) through its dialog. Each gets its test as it's added,
  in its own shape: Telegram's and Pushover's stand-ins record theirs (never the real services), Gotify keeps its
  message with a priority. The list never shows a token, and a refusal says why.
- Settings › Shared variables: one for the apps that pick it, one for production and one for previews of every app. A Git
  app and an app from an image pick the first on their Environment tabs; Settings lists both as not live yet, and Apply
  to all makes it live in both (a deploy without a build, a recreate of the container): the Git app's environment and
  the image app's container have it and the production one, not the previews' one. Changed in Settings, the value is
  listed again for both, and Apply to all brings the new one.
- A picked restore of the image app, once its shared variable is gone here and another one has a value of its own here:
  the restore's summary says the one here keeps its value; the gone one comes back for the app alone, picked by it.

About 3 minutes with the rig's test timings: one test-app build, a backup of one app, Gotify's and redis's images once
per rig volume. What it made is removed at the end.
"""
import os
import re
import shutil
import tempfile
from urllib.parse import parse_qs

import pytest

from e2e.engine import docker
from e2e.net import call, get, get_json
from e2e.standin import Notify
from e2e.wait import until
from test_21_notifications import add_destination, remove_all, row_text, rows, section as notify_section
from test_29_mcp import make_token, tool
from test_40_save_restore import restoring_text, save_backup, upload_and_open

GOTIFY = "gbe2e-gotify"
# The first of these that pulls (gotify/server's own tags): never the real gotify.net, a server of its own in the rig.
GOTIFY_IMAGES = ["gotify/server:2.6.3", "gotify/server:2.6.1", "gotify/server:2.5.0"]
GOTIFY_ADMIN = ("admin", "e2e-gotify-admin")
REDIS = "redis:8-alpine"
# Made-up values only (R3): a bot token's shape, a chat, and Pushover's 30 letters and digits.
BOT_TOKEN = "123456789:e2e-telegram-bot-token-0000"
CHAT = "-1001234567890"
PUSHOVER_USER = "e2euserkey00000000000000000000"
PUSHOVER_APP = "e2eapptoken0000000000000000000"

SHARED = "#shared-variables"
GREETING, PROD, PREVIEW = "E2E_SHARED_GREETING", "E2E_SHARED_PROD", "E2E_SHARED_PREVIEW"


def flat(text):
    return " ".join((text or "").split())


def basic(user, password):
    import base64
    return {"Authorization": "Basic " + base64.b64encode(f"{user}:{password}".encode()).decode()}


def have_image(image, tries=3):
    """The image in the rig's engine, pulled when it isn't there: a pull the engine fails for a moment (a containerd
    lease gone missing) is tried again."""
    import time

    def there():
        return docker("image", "inspect", "--format", "{{.Id}}", image, check=False).strip().startswith("sha256:")
    for _ in range(tries):
        if there():
            return True
        docker("pull", "-q", image, check=False, timeout=300)
        time.sleep(2)
    return there()


# ---- Notifications ----

@pytest.fixture(scope="module")
def gotify():
    """A real Gotify server on the rig's network, with an application for Gitberth: (its address, the app's token)."""
    docker("rm", "-fv", GOTIFY, check=False)
    image = next((candidate for candidate in GOTIFY_IMAGES if have_image(candidate, tries=2)), None)
    assert image, f"none of {GOTIFY_IMAGES} could be pulled"
    docker("run", "-d", "--name", GOTIFY, "--network", "gbe2e", "-e", f"GOTIFY_DEFAULTUSER_PASS={GOTIFY_ADMIN[1]}", image)
    try:
        url = f"http://{GOTIFY}"
        until(lambda: get(f"{url}/health")[0] == 200, 120, "Gotify to be up", interval=2, seen=lambda: get(f"{url}/health"))
        status, _, text = call("POST", f"{url}/application", {"name": "gitberth", "description": "e2e"}, basic(*GOTIFY_ADMIN))
        assert status == 200, (status, text)
        import json
        yield url, json.loads(text)["token"]
    finally:
        docker("rm", "-fv", GOTIFY, check=False)


def gotify_messages(url):
    status, _, text = call("GET", f"{url}/message?limit=20", None, basic(*GOTIFY_ADMIN))
    if status != 200:
        return []
    import json
    return json.loads(text).get("messages") or []


def test_telegram_gotify_and_pushover_each_get_their_test_in_their_own_shape(page, gitberth, standins, gotify):
    notify = Notify(standins)
    gotify_url, gotify_token = gotify
    since = standins.seq()
    ui = gitberth.db.setting("ui.address")
    try:
        said = [
            add_destination(gitberth, page, "Telegram", {"Name": "Ops chat", "Bot token": BOT_TOKEN, "Chat ID": CHAT}),
            add_destination(gitberth, page, "Gotify", {"Name": "Home server", "Server address": gotify_url, "Application token": gotify_token}),
            add_destination(gitberth, page, "Pushover", {"Name": "Phone", "User key": PUSHOVER_USER, "API token": PUSHOVER_APP}),
        ]
        assert all(s.endswith(", and a test went there.") for s in said), said

        # Telegram: the bot's sendMessage, the chat, the title in bold and the link, no preview.
        sent = notify.wait(since, Notify.TELEGRAM)[0]
        assert sent["path"] == f"/bot{BOT_TOKEN}/sendMessage" and sent["method"] == "POST", sent
        body = sent["body"]
        assert (body["chat_id"], body["parse_mode"], body["link_preview_options"]) == (CHAT, "HTML", {"is_disabled": True}), body
        assert "<b>Gitberth can reach Ops chat</b>" in body["text"] and f'<a href="{ui}settings#notifications">Open in Gitberth</a>' in body["text"], body

        # Pushover: a form with the application's token and the user's key in the body, never in the URL.
        sent = notify.wait(since, Notify.PUSHOVER)[0]
        assert sent["path"] == "/1/messages.json" and not sent["query"], sent
        form = {k: v[0] for k, v in parse_qs(sent["body_text"]).items()}
        assert (form["token"], form["user"], form["title"], form["priority"]) == (PUSHOVER_APP, PUSHOVER_USER, "Gitberth can reach Phone", "0"), form
        assert form["url"] == f"{ui}settings#notifications" and "This is a test from Settings" in form["message"], form

        # Gotify: a real server took it, with the priority for news and the link to open.
        message = until(lambda: next((m for m in gotify_messages(gotify_url) if m.get("title") == "Gitberth can reach Home server"), None), 30,
                        "Gotify to have the test", seen=lambda: gotify_messages(gotify_url))
        assert message["priority"] == 4, message
        assert message["extras"]["client::notification"]["click"]["url"] == f"{ui}settings#notifications", message

        # The list: where each goes, never a token or a key.
        notify_section(gitberth, page)
        assert "Telegram · chat -1001234567890" in row_text(page, "Ops chat")
        assert f"Gotify · {gotify_url}" in row_text(page, "Home server")
        assert "Pushover · user e2••••" in row_text(page, "Phone")
        shown = flat(page.locator("#notifications").inner_text())
        assert BOT_TOKEN not in shown and PUSHOVER_APP not in shown and PUSHOVER_USER not in shown and gotify_token not in shown
        raw = gitberth.db.setting("notify.destinations") or ""
        assert raw and BOT_TOKEN not in raw and PUSHOVER_USER not in raw and gotify_token not in raw

        # A refusal says why, in Telegram's words.
        notify.answer(Notify.TELEGRAM, 400, times=1, body={"ok": False, "error_code": 400, "description": "Bad Request: chat not found"})
        rows(page).filter(has_text="Ops chat").get_by_role("button", name="Send a test to Ops chat").click()
        said = gitberth.snackbar(page, r"^The test didn't go")
        assert said == "The test didn't go: Telegram didn't take it (400): chat not found. Check the chat's ID, and that the bot is in the chat.", said
        assert not gitberth.errors(page), gitberth.errors(page)
    finally:
        remove_all(gitberth)


# ---- Shared variables ----

def shared_section(gitberth, page):
    gitberth.open(page, "/settings#shared-variables")
    s = page.locator(SHARED)
    s.wait_for()
    return s


def add_shared(gitberth, page, name, value, scope="All deploys", used_by="Every app"):
    """Settings › Shared variables › Add a shared variable, filled in as someone does."""
    s = shared_section(gitberth, page)
    s.get_by_role("button", name="Add a shared variable").click()
    dialog = page.get_by_role("dialog")
    dialog.wait_for()
    dialog.locator("#sv-name").fill(name)
    dialog.locator("#sv-value").fill(value)
    dialog.get_by_role("radio", name=scope, exact=True).click()
    dialog.get_by_role("radio", name=used_by, exact=True).click()
    dialog.get_by_role("button", name="Add", exact=True).click()
    return gitberth.snackbar(page, rf"^Saved {re.escape(name)}\.")


def edit_shared(gitberth, page, name, value):
    s = shared_section(gitberth, page)
    s.get_by_role("button", name=f"Edit {name}", exact=True).click()
    dialog = page.get_by_role("dialog")
    dialog.wait_for()
    dialog.locator("#sv-value").fill(value)
    dialog.get_by_role("button", name="Save", exact=True).click()
    return gitberth.snackbar(page, rf"^Saved {re.escape(name)}\.")


def remove_shared(gitberth, page, name):
    s = shared_section(gitberth, page)
    s.get_by_role("button", name=f"Remove {name}", exact=True).click()
    page.get_by_role("dialog").get_by_role("button", name="Remove", exact=True).click()
    gitberth.snackbar(page, rf"^Removed {re.escape(name)}\.")


def pick(gitberth, page, key, name):
    """The app's Environment tab › Shared variables: pick it, Use it."""
    gitberth.open(page, f"/apps/{key}/environment")
    card = page.locator("#sec-env-shared")
    card.wait_for()
    card.locator("select").select_option(label=name)
    card.get_by_role("button", name="Use it").click()
    said = gitberth.snackbar(page, r" uses ")
    assert said.endswith("It's live once it's applied."), said
    until(lambda: card.locator(f".gb-envrow[data-shared='{name}']").count() == 1, 15, f"{name} on the card")
    return card


def pending_apps(section):
    return section.locator("#shared-pending .gb-notirow").evaluate_all("els => els.map(e => e.dataset.app)")


def apply_all(gitberth, page, keys):
    """Settings lists every one of the apps as not live yet; Apply to all (or Apply, for one)."""
    s = shared_section(gitberth, page)
    until(lambda: set(keys) <= set(pending_apps(s)), 30, f"{keys} to be listed as not live yet", seen=lambda: flat(s.inner_text())[:600])
    button = s.get_by_role("button", name=re.compile(r"^Apply to all \d+$"))
    if button.count():
        button.click()
        said = gitberth.snackbar(page, r"^Applied to ")
    else:
        s.get_by_role("button", name=re.compile(r"^Apply the shared variables to ")).first.click()
        said = gitberth.snackbar(page, r".")
    return said


@pytest.fixture(scope="module")
def world(gitberth, github, standins):
    """A Git app (the rig's test app) and an app from an image (redis), and an Admin token for the tools."""
    from types import SimpleNamespace
    page = gitberth.new_page()
    w = SimpleNamespace(cleanup=[])
    try:
        repo = github.create_repo(f"sv-{os.urandom(2).hex()}", files={"marker.txt": "shared v1"})
        w.git = gitberth.create_git_app(page, repo.url)
        w.first = gitberth.wait_deploy(w.git.id, timeout=420)
        assert have_image(REDIS), f"{REDIS} couldn't be pulled"
        w.token, _ = make_token(gitberth, page, f"sv-admin-{os.urandom(2).hex()}", "Admin")
        w.image_name = f"sv-cache-{os.urandom(2).hex()}"
        error, made = tool(gitberth, w.token, "create_app", {"source": "image", "image": REDIS, "name": w.image_name, "wait": True}, timeout=300)
        assert not error, made
        w.image = made
        row = until(lambda: gitberth.db.app_by_id(made["id"]), 30, "the image app in Gitberth's database")
        w.image_container = row["Container"] or f"gb-{row['Slug']}"
        page.context.close()
        yield w
    finally:
        cleanup = gitberth.new_page()
        try:
            token = getattr(w, "token", None)
            if token:
                # The shared variables, each by its name and scope; one that's gone already says so, which is fine.
                for name, scope in ((GREETING, "all"), (PROD, "production"), (PREVIEW, "previews")):
                    tool(gitberth, token, "set_shared_variable", {"name": name, "scope": scope, "remove": True})
                # The image app (or the one a restore brought back), by its name: once nothing is changing its container
                # (a restore's last step may still hold it for a moment).
                name = getattr(w, "image_name", None)
                for row in gitberth.db.query("SELECT * FROM Apps WHERE Name = ?", name) if name else []:
                    key = row["Container"] or f"gb-{row['Slug']}"

                    def deleted(key=key, row=row):
                        error, said = tool(gitberth, token, "delete_app", {"app": key, "confirm": row["Name"], "remove_volumes": True}, timeout=300)
                        return None if error and "already changing" in str(said) else (error, said)
                    error, said = until(deleted, 120, f"{key} to be deleted", interval=3)
                    if error:
                        print(f"[e2e] couldn't delete {key}: {said}")
            if getattr(w, "git", None) is not None and gitberth.db.app(w.git.slug) is not None:
                gitberth.wait_idle(w.git.id, timeout=300)
                gitberth.delete_app(cleanup, w.git)
        except Exception as e:  # noqa: BLE001 - cleaning up never hides the scenario's own failure
            print(f"[e2e] couldn't remove what group 50 made: {e}")
        finally:
            cleanup.context.close()


def test_a_shared_variable_picked_by_a_git_app_and_an_image_app_is_applied_to_both_changed_and_applied_again(page, gitberth, world, engine):
    w = world
    assert add_shared(gitberth, page, GREETING, "hello-v1", used_by="Apps that pick it").startswith(f"Saved {GREETING}.")
    add_shared(gitberth, page, PROD, "prod-only", scope="Production")
    add_shared(gitberth, page, PREVIEW, "previews-only", scope="Previews")
    s = shared_section(gitberth, page)
    row = flat(s.locator(f".gb-envrow[data-shared='{GREETING}']").inner_text())
    assert "hello-v1" in row and "No app yet" in row, row

    # Each app picks it on its Environment tab.
    card = pick(gitberth, page, w.git.key, GREETING)
    assert "Not live yet" in flat(card.inner_text()), flat(card.inner_text())
    pick(gitberth, page, w.image_container, GREETING)

    # Settings lists both, and Apply to all makes it live in each: a deploy without a build, a recreate.
    last = gitberth.db.last_deployment_id(w.git.id)
    apply_all(gitberth, page, [w.git.container, w.image_container])
    deploy = gitberth.wait_deploy(w.git.id, after=last, timeout=300)
    assert deploy["Trigger"] == "ConfigChange", deploy
    lan = gitberth.lan_url(w.git.id)
    env = until(lambda: (lambda e: e if e and e.get(GREETING) == "hello-v1" else None)(get_json(f"{lan}/env")), 60, "the Git app to have the shared value",
                seen=lambda: {k: v for k, v in (get_json(f"{lan}/env") or {}).items() if k.startswith("E2E_")})
    assert env.get(PROD) == "prod-only" and PREVIEW not in env, {k: v for k, v in env.items() if k.startswith("E2E_")}
    image_env = until(lambda: (lambda e: e if e.get(GREETING) == "hello-v1" else None)(engine.env(w.image_container)), 120,
                      "the image app's container to have the shared value", seen=lambda: {k: v for k, v in engine.env(w.image_container).items() if k.startswith("E2E_")})
    assert image_env.get(PROD) == "prod-only" and PREVIEW not in image_env, image_env
    log = gitberth.deploy_log(deploy["Id"])
    assert f"Using 2 shared variables from Settings › Shared variables: {GREETING}, {PROD}" in log, log[-2000:]
    until(lambda: not ({w.git.container, w.image_container} & set(pending_apps(shared_section(gitberth, page)))), 60, "nothing to be listed as not live")

    # Changed: both are listed again with what changed, and Apply to all brings the new value.
    edit_shared(gitberth, page, GREETING, "hello-v2")
    s = shared_section(gitberth, page)
    until(lambda: {w.git.container, w.image_container} <= set(pending_apps(s)), 30, "both apps to be listed again", seen=lambda: flat(s.inner_text())[:600])
    assert f"{GREETING} changed" in flat(s.locator(f"#shared-pending .gb-notirow[data-app='{w.git.container}']").inner_text())
    last = gitberth.db.last_deployment_id(w.git.id)
    apply_all(gitberth, page, [w.git.container, w.image_container])
    gitberth.wait_deploy(w.git.id, after=last, timeout=300)
    until(lambda: (get_json(f"{lan}/env") or {}).get(GREETING) == "hello-v2", 60, "the Git app to have the new value")
    until(lambda: engine.env(w.image_container).get(GREETING) == "hello-v2", 120, "the image app to have the new value",
          seen=lambda: engine.env(w.image_container).get(GREETING))
    # The image app's row says the value is Gitberth's, from the shared variable.
    gitberth.open(page, f"/apps/{w.image_container}/environment")
    page.locator("#sec-env .gb-envtbl").wait_for()
    tagged = page.locator("#sec-env .gb-envrow", has=page.locator(".gb-tag[data-tip='app.env.shared.in-container']")).filter(has_text=GREETING)
    until(lambda: tagged.count() == 1, 30, "the row of the shared value to say Shared", seen=lambda: flat(page.locator("#sec-env").inner_text())[:500])
    assert not gitberth.errors(page), gitberth.errors(page)


def test_a_picked_restore_brings_back_the_shared_variables_an_app_used_without_overwriting_one_here(new_page, gitberth, world, engine):
    w = world
    page = new_page()
    folder = tempfile.mkdtemp(prefix="gbe2e-shared-")
    try:
        item = f"app:{w.image['id']}"
        path = save_backup(gitberth, page, folder, {"gitberth", item})
        # Here, afterwards: GREETING is gone, PROD has a value of its own, and the image app is deleted.
        remove_shared(gitberth, page, GREETING)
        edit_shared(gitberth, page, PROD, "prod-here")
        name = gitberth.db.app_by_id(w.image["id"])["Name"]
        error, gone = tool(gitberth, w.token, "delete_app", {"app": w.image_container, "confirm": name, "remove_volumes": True}, timeout=300)
        assert not error, gone
        until(lambda: gitberth.db.app_by_id(w.image["id"]) is None, 60, "the image app to be gone")

        gitberth.open(page, "/settings#backup")
        page.locator("#backup #gb-restore-file").wait_for(state="attached", timeout=30_000)
        upload_and_open(page, path)
        summary = page.locator("#bk-summary")
        row = summary.locator(f"li[data-item='{item}']")
        row.locator("input[type=checkbox]").check()
        until(lambda: "is here with another value: it keeps that one, and the app uses it." in flat(row.inner_text()), 15,
              "the row to say the shared variable here keeps its value", seen=lambda: flat(row.inner_text()))
        assert f"The shared variable {PROD} (Production)" in flat(row.inner_text()), flat(row.inner_text())
        summary.get_by_role("button", name="Restore the picked items").click()
        gitberth.confirm(page, "Restore")
        page.wait_for_url(re.compile(r"/restoring\?picked=1$"), timeout=60_000)
        title = page.locator("h1.gb-display")
        until(lambda: title.inner_text().strip().startswith("Restored"), 600, "the picked restore to end", interval=2, seen=lambda: restoring_text(page))
        assert title.inner_text().strip() == "Restored", restoring_text(page)
        log = flat(page.locator(".gb-terminal-body").inner_text())
        assert f"the shared variable {GREETING} came back" in log, log[-1500:]
        assert f"the shared variable {PROD} (Production) here keeps its own value, and it uses that one" in log, log[-1500:]

        # The app is back; GREETING came back for it alone, picked by it; PROD here kept its value.
        restored = until(lambda: gitberth.db.one("SELECT * FROM Apps WHERE Name = ?", name), 60, "the restored app")
        w.image_key = restored["Container"] or f"gb-{restored['Slug']}"
        greeting = gitberth.db.one("SELECT * FROM SharedVariables WHERE Key = ?", GREETING)
        assert greeting and greeting["EveryApp"] == 0, greeting
        assert gitberth.db.query("SELECT AppId FROM SharedVariableApps WHERE SharedVariableId = ?", greeting["Id"]) == [{"AppId": restored["Id"]}]
        s = shared_section(gitberth, page)
        assert "prod-here" in flat(s.locator(f".gb-envrow[data-shared='{PROD}']").inner_text())
        assert "hello-v2" in flat(s.locator(f".gb-envrow[data-shared='{GREETING}']").inner_text())
        assert not gitberth.errors(page), gitberth.errors(page)
    finally:
        shutil.rmtree(folder, ignore_errors=True)
