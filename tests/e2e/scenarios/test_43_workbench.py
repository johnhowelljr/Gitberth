"""Scenario 43: terminal, files and config files (B3).

- An uploaded app (nginx with a VOLUME), made through the API. Its terminal's WebSocket refuses a browser that isn't
  signed in, a socket without a ticket (or with a made-up one), and one from another site's page (Origin). Its Terminal
  tab connects and runs a command typed into it; a click reaches a program that asked for the mouse (as the terminal's
  own bytes); and the app's Activity has the terminal opened and closed. A shell that ends says its exit code, and a page
  that can't load the terminal's script says so.
- Its Files tab uploads a file chosen with its button into the volume (owned like the folder; nginx then serves it), and
  files dropped while an upload runs once it's done; makes a folder, renames, downloads and deletes a file; a folder
  swapped for a link out of the volume meanwhile is refused. Leaving the tab lets go of its drop zone.
- One helper container serves all of that: made by the tab's first look, with the volume read-only at /mnt and writable
  only at /w. One removed under the tab is replaced at the next look, with nothing said; leaving the tab removes it, and so
  does closing a page that was on the tab.
- Its Settings tab's Config files: one added is mounted at the app's next deploy and served; its contents changed are seen
  by the app at once, with no deploy.
"""
import base64
import http.client
import os
import re
import tempfile
from urllib.parse import urlsplit

from e2e.engine import docker
from e2e.gitberth import App
from e2e.net import get
from e2e.wait import until
from test_29_mcp import make_token
from test_46_uploads import choose_files, drag, flat, upload_api, zip_bytes

DOCKERFILE = """FROM nginx:alpine
COPY index.html /usr/share/nginx/html/index.html
VOLUME /usr/share/nginx/html/data
EXPOSE 80
"""
DATA = "/usr/share/nginx/html/data"
CONFIG = "/usr/share/nginx/html/conf.txt"
# The Files tab lists, and changes, a volume through a helper container of Gitberth's own image, which a busy host can be
# slow to start: its answers are waited for up to two minutes (ms). Each wait ends as soon as the answer is there.
FILES = 120_000


def site(name):
    return zip_bytes([(f"{name}/Dockerfile", DOCKERFILE), (f"{name}/index.html", f"<!doctype html><title>{name}</title><h1>{name}</h1>")])


def handshake(gitberth, page, path, origin=None, signed_in=True):
    """A WebSocket opening handshake to Gitberth, as a browser sends it: (status, the answer's text)."""
    u = urlsplit(gitberth.url(path))
    headers = {"Connection": "Upgrade", "Upgrade": "websocket", "Sec-WebSocket-Version": "13", "Sec-WebSocket-Key": base64.b64encode(os.urandom(16)).decode()}
    if signed_in:
        headers["Cookie"] = "; ".join(f"{c['name']}={c['value']}" for c in page.context.cookies())
    if origin:
        headers["Origin"] = origin
    conn = http.client.HTTPConnection(u.hostname, u.port, timeout=15)
    try:
        conn.request("GET", u.path + (f"?{u.query}" if u.query else ""), headers=headers)
        r = conn.getresponse()
        return r.status, r.read().decode(errors="replace")
    finally:
        conn.close()


def row(page, name):
    return page.locator(f".gb-files-row[data-name='{name}']")


def files_helpers(engine):
    """The Files tab's helper containers in the rig's engine, by name: {name: its mounts' {destination: RW}}."""
    return {c["Names"]: {m["Destination"]: m["RW"] for m in (engine.inspect(c["Names"]) or {}).get("Mounts", [])}
            for c in engine.containers(label="gitberth.helper=files")}


def answer_dialog(page, value):
    dialog = page.get_by_role("dialog")
    dialog.wait_for()
    dialog.locator("#gb-file-name").fill(value)
    dialog.get_by_role("button", name="OK", exact=True).click()
    dialog.wait_for(state="detached")


def test_terminal_files_and_config_files(page, new_page, gitberth, apps, uniq, engine):
    name = uniq("wb")
    token, _ = make_token(gitberth, page, uniq("wbt"), "Admin")
    status, answer = upload_api(gitberth, token, name, f"{name}.zip", site(name), wait=True)
    assert status == 200 and answer["deploy"]["status"] == "Succeeded", (status, answer)
    app = apps.track(App(answer["id"], gitberth.db.app_by_id(answer["id"])["Slug"], name))
    url = gitberth.lan_url(app.id)
    until(lambda: name in get(url + "/")[1], 60, f"{url} to answer", seen=lambda: get(url + "/"))
    own = f"{urlsplit(gitberth.url('/')).scheme}://{urlsplit(gitberth.url('/')).netloc}"

    # ---- The terminal's WebSocket refuses what isn't Gitberth's own page with a ticket.
    gitberth.open(page, f"/apps/{app.key}")
    assert handshake(gitberth, page, "/terminal", own, signed_in=False)[0] == 401
    status, said = handshake(gitberth, page, "/terminal", own)
    assert status == 403 and "ticket is missing" in said, (status, said)
    status, said = handshake(gitberth, page, "/terminal?ticket=made-up", own)
    assert status == 403 and "ticket is missing" in said, (status, said)
    status, said = handshake(gitberth, page, "/terminal?ticket=made-up", "http://evil.example")
    assert status == 403 and "Gitberth's own pages" in said, (status, said)

    # ---- A page that can't load the terminal's script (xterm.js): Connect says so, and the page can be reloaded.
    broken = new_page()
    broken.route(re.compile(r"/lib/xterm/xterm\.js"), lambda route: route.abort())
    gitberth.open(broken, f"/apps/{app.key}/terminal")
    broken_card = broken.locator("#gb-terminal-card")
    broken_card.get_by_role("button", name="Connect", exact=True).click()
    until(lambda: "The terminal's script didn't load: reload the page." in flat(broken_card.inner_text()), 30,
          "the terminal to say its script didn't load", seen=lambda: flat(broken_card.inner_text()))
    assert broken_card.get_by_role("button", name="Connect again").count() == 1
    broken.context.close()

    # ---- The Terminal tab: a command typed in runs in the app's container.
    gitberth.open(page, f"/apps/{app.key}/terminal")
    card = page.locator("#gb-terminal-card")
    card.get_by_role("button", name="Connect", exact=True).click()
    until(lambda: "connected" in flat(card.locator(".gb-card-sub").inner_text()), 30, "the terminal to connect",
          seen=lambda: flat(card.inner_text()))
    page.locator("#gb-term").click()
    rows = page.locator("#gb-term .xterm-rows")
    # Typed once the shell shows its prompt, as someone would: before it, the shell is still setting up its line (and
    # redrawing it for the page's size), and what's typed meanwhile can be lost (once: "echo hi-$((6*7)etc/hostname").
    until(lambda: rows.inner_text().rstrip().endswith(("#", "$")), 30, "the shell's prompt", seen=lambda: rows.inner_text())
    page.keyboard.type("echo hi-$((6*7)) && cat /etc/hostname")
    page.keyboard.press("Enter")
    until(lambda: "hi-42" in rows.inner_text(), 30, "the command's output in the terminal", seen=lambda: rows.inner_text())
    # A program that asks for the mouse (X10 reports, as mc or htop do; cat -v shows what it gets): a click reaches it.
    page.keyboard.type("printf '\\033[?1000h'; cat -v")
    page.keyboard.press("Enter")
    page.wait_for_timeout(1000)
    box = page.locator("#gb-term").bounding_box()
    page.mouse.click(box["x"] + box["width"] / 2, box["y"] + box["height"] / 2)
    until(lambda: "^[[M" in rows.inner_text(), 30, "the click to reach the program as a mouse report", seen=lambda: rows.inner_text()[-400:])
    page.keyboard.press("Control+c")
    page.keyboard.type("printf '\\033[?1000l'")
    page.keyboard.press("Enter")
    card.get_by_role("button", name="Disconnect").click()
    until(lambda: "Connect again" in flat(card.inner_text()), 30, "the terminal to close", seen=lambda: flat(card.inner_text()))
    notes = lambda: [a["Text"] for a in gitberth.db.activity(app.id) if a["Kind"] == "Terminal"]
    until(lambda: any(t.startswith("Terminal closed after") for t in notes()), 30, "the terminal's closing on the Activity", seen=notes)
    assert any(t.startswith("Terminal opened by admin") and "/bin/sh" in t for t in notes()), notes()

    # A shell that ends by itself: the terminal says how it ended.
    card.get_by_role("button", name="Connect again").click()
    until(lambda: "connected" in flat(card.locator(".gb-card-sub").inner_text()), 30, "the terminal to connect again",
          seen=lambda: flat(card.inner_text()))
    page.locator("#gb-term").click()
    page.keyboard.type("exit 3")
    page.keyboard.press("Enter")
    until(lambda: "The shell ended (exit code 3)." in flat(card.inner_text()), 30, "the terminal to say the shell's exit code",
          seen=lambda: flat(card.inner_text()))
    assert card.get_by_role("button", name="Connect again").count() == 1

    # ---- The Files tab: the volume, an upload owned like its folder (and served), a folder, rename, download, delete.
    engine.exec(app.container, "chown", "101:101", DATA)
    gitberth.open(page, f"/apps/{app.key}/files")
    page.locator("#gb-files-card").wait_for()
    assert DATA in page.locator("#gb-files-mount").inner_text()
    # Its first look made the tab's one helper: the volume read-only at /mnt, and writable only at /w, for changes.
    page.locator("#gb-files-card .gb-files-empty, #gb-files-card .gb-files-row[data-name]").first.wait_for(timeout=FILES)
    helpers = files_helpers(engine)
    assert len(helpers) == 1, helpers
    helper, mounts = next(iter(helpers.items()))
    assert mounts == {"/mnt": False, "/w": True}, mounts
    upload = os.path.join(tempfile.mkdtemp(prefix="gbe2e-files-"), "hello.txt")
    with open(upload, "w", encoding="utf-8") as f:
        f.write(f"hello from {name}\n")
    zone = page.locator("#gb-files-zone")
    choose_files(page, zone.get_by_role("button", name="Choose files"), upload, timeout=FILES)
    row(page, "hello.txt").wait_for(timeout=FILES)
    assert "101:101" in flat(row(page, "hello.txt").inner_text()), flat(row(page, "hello.txt").inner_text())
    until(lambda: get(url + "/data/hello.txt")[1] == f"hello from {name}\n", 20, "nginx to serve the uploaded file", seen=lambda: get(url + "/data/hello.txt"))

    # A drag over the zone that leaves again: it lights up, then not.
    drag(page, zone, [("passing.txt", "passing by\n")], events=("dragenter", "dragover"))
    until(lambda: "gb-dropzone--over" in (zone.get_attribute("class") or ""), 5, "the zone to light up under the drag")
    drag(page, zone, [("passing.txt", "passing by\n")], events=("dragleave",))
    until(lambda: "gb-dropzone--over" not in (zone.get_attribute("class") or ""), 5, "the zone to go back as the drag leaves")
    assert row(page, "passing.txt").count() == 0

    # Files dropped while an upload runs wait for it, then go. The first upload is held on its way (the ones after go).
    gate, uploads = [], re.compile(r"/files/upload\?")
    page.route(uploads, lambda route: route.continue_() if gate else gate.append(route))
    first = os.path.join(os.path.dirname(upload), "first.txt")
    with open(first, "w", encoding="utf-8") as f:
        f.write("first\n")
    choose_files(page, zone.get_by_role("button", name="Choose files"), first, timeout=FILES)
    until(lambda: (page.wait_for_timeout(200), gate)[1], 30, "the first upload to be on its way")
    drag(page, zone, [("second.txt", "second\n")])
    page.wait_for_timeout(500)
    assert len(gate) == 1, "the dropped file didn't wait for the upload under way"
    gate[0].continue_()
    row(page, "first.txt").wait_for(timeout=FILES)
    row(page, "second.txt").wait_for(timeout=FILES)
    until(lambda: get(url + "/data/second.txt")[1] == "second\n", 20, "nginx to serve the dropped file", seen=lambda: get(url + "/data/second.txt"))
    page.unroute(uploads)

    page.locator("#gb-files-card").get_by_role("button", name="New folder").click(timeout=FILES)
    answer_dialog(page, "docs")
    row(page, "docs").wait_for(timeout=FILES)

    page.get_by_role("button", name="Rename hello.txt", exact=True).click(timeout=FILES)
    answer_dialog(page, "hi.txt")
    row(page, "hi.txt").wait_for(timeout=FILES)
    assert row(page, "hello.txt").count() == 0

    with page.expect_download(timeout=FILES) as download:
        page.get_by_role("button", name="Download hi.txt", exact=True).click(timeout=FILES)
    with open(download.value.path(), encoding="utf-8") as f:
        assert f.read() == f"hello from {name}\n"

    page.get_by_role("button", name="Delete hi.txt", exact=True).click(timeout=FILES)
    gitberth.confirm(page, "Delete")
    until(lambda: row(page, "hi.txt").count() == 0, FILES / 1000, "hi.txt to go")
    assert get(url + "/data/hi.txt")[0] == 404
    # Every look, upload, change and download since went through that one helper.
    assert list(files_helpers(engine)) == [helper], files_helpers(engine)

    # The helper removed under the tab (as someone's docker rm would): the next look starts another, and nothing is said.
    docker("rm", "-fv", helper)
    row(page, "docs").get_by_role("button", name="docs", exact=True).click()
    page.locator("#gb-files-card .gb-files-empty", has_text="This folder is empty.").wait_for(timeout=FILES)
    assert page.locator("#gb-files-card .gb-banner", has_text="It couldn't be read").count() == 0, flat(page.locator("#gb-files-card").inner_text())
    helpers = files_helpers(engine)
    assert len(helpers) == 1 and helper not in helpers, (helper, helpers)
    page.locator(".gb-crumb").first.click()
    row(page, "docs").wait_for(timeout=FILES)

    # A folder swapped for a link out of the volume, while the page still shows it: refused.
    engine.exec(app.container, "sh", "-c", f"rm -r {DATA}/docs && ln -s /etc {DATA}/docs")
    row(page, "docs").get_by_role("button", name="docs", exact=True).click()
    banner = page.locator("#gb-files-card .gb-banner", has_text="It couldn't be read")
    banner.wait_for(timeout=FILES)
    assert "leads outside the volume" in flat(banner.inner_text()), flat(banner.inner_text())

    # ---- A config file: mounted at the next deploy, and its contents changed in place. The Settings tab is opened from
    # the tab bar, as someone does: the Files tab lets go of its drop zone and its helper as it goes.
    page.locator(".gb-tabbar .gb-tabbar-item", has_text="Settings").click()
    page.wait_for_url(re.compile(r"/settings$"))
    until(lambda: not files_helpers(engine), 30, "the Files tab's helper to go with the tab", seen=lambda: files_helpers(engine))

    # A page closed while it's on the Files tab: its circuit ends, and the helper its look made goes with it.
    other = new_page()
    gitberth.open(other, f"/apps/{app.key}/files")
    row(other, "first.txt").wait_for(timeout=FILES)
    assert len(files_helpers(engine)) == 1, files_helpers(engine)
    other.close()
    until(lambda: not files_helpers(engine), 30, "the helper to go with the closed page", seen=lambda: files_helpers(engine))

    section = page.locator("#sec-configs")
    section.wait_for()
    section.get_by_role("button", name="Add config file").click()
    section.locator("#cfg-path").fill(CONFIG)
    section.locator("#cfg-content").fill("config v1\n")
    section.locator("#gb-cfg-editor").get_by_role("button", name="Add config file").click()
    said = flat(gitberth.snackbar(page, r"^Added /usr/share/nginx/html/conf\.txt"))
    assert "next deploy mounts it" in said, said
    entry = section.locator(f".gb-cfg[data-path='{CONFIG}']")
    entry.wait_for()
    assert "At the next deploy" in flat(entry.inner_text()), flat(entry.inner_text())
    status, answer = upload_api(gitberth, token, app.key, f"{name}.zip", site(name), wait=True)
    assert status == 200 and answer["deploy"]["status"] == "Succeeded", (status, answer)
    until(lambda: get(url + "/conf.txt")[1] == "config v1\n", 30, "the app to serve its config file", seen=lambda: get(url + "/conf.txt"))
    mounts = [m for m in engine.inspect(app.container)["Mounts"] if m["Destination"] == CONFIG]
    assert len(mounts) == 1 and mounts[0]["RW"] is False, mounts

    gitberth.open(page, f"/apps/{app.key}/settings")
    section = page.locator("#sec-configs")
    section.locator(f".gb-cfg[data-path='{CONFIG}']").wait_for()
    assert "Mounted" in flat(section.locator(f".gb-cfg[data-path='{CONFIG}']").inner_text())
    section.get_by_role("button", name=f"Change {CONFIG}", exact=True).click()
    section.locator("#cfg-content").fill("config v2\n")
    section.locator("#gb-cfg-editor").get_by_role("button", name="Save config file").click()
    said = flat(gitberth.snackbar(page, r"^Saved /usr/share/nginx/html/conf\.txt"))
    assert "sees the new contents at once" in said, said
    until(lambda: get(url + "/conf.txt")[1] == "config v2\n", 20, "the app to see the new contents, with no deploy", seen=lambda: get(url + "/conf.txt"))
    assert not gitberth.errors(page), gitberth.errors(page)
