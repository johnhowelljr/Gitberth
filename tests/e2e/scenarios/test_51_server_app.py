"""Scenario 51: an app that runs on a Proxmox server (Engines, M4b2).

Skipped unless the run is given a test server on its stdin (run.sh test with E2E_STDIN=1; e2e/given.py): the lines
PVE_ADDRESS= (its address, without the port when it's 8006), PVE_TOKEN_ID= and PVE_TOKEN_SECRET=, read into the runner's
memory only. The token is typed into Settings › Engines, where Gitberth keeps it encrypted, and used here only to read
the server's lists; it's never printed, and the pages showing it have its ID blurred.

- Settings › Engines: the server added (its certificate, then the token), its templates on local, disks on local-lvm,
  bridge vmbr0, and the numbers 9000-9099 for Gitberth's containers.
- New app › Git repository: the test app (its Dockerfile declares VOLUME /data) Runs on the server; its first deploy
  builds it here, ships it there and starts it.
- It answers at its own address on the LAN, its Logs show its output, its Terminal runs a command, and its Files tab
  writes a file into its volume, which the app then reads.
- A domain routes to it through the Cloudflare stand-in, the fake cloudflared and Gitberth's edge, whose server for it
  proxies to its own address there: nothing of it is published on this host.
- What it runs besides its app (M6a1): a release command and a config file set on its Settings tab, and a scheduled
  command on its Overview, before its redeploy. The redeploy runs the release command in the new container before its
  app starts (it writes into the app's volume, and its output is in the deploy's log), the config file is in the new
  container, Run now runs the command in the running container there, and get_app_logs reads its logs since a time.
- A redeploy keeps its address and the file.
- Watching it there (M6a2): its image's health check (the test app with one of its own) shows as Healthy in Apps, from its
  agent; the dashboard counts the server's containers as Apps does; and once its check fails, Gitberth restarts it
  through the server (its Activity says so), and it shows Healthy again once its check passes.
- Deleting it with its volumes leaves no container, disk or template of it on the server (read through the API, read
  only); then the server is removed from Settings › Engines.
- A template with one service installed onto the server (M6b2): Vikunja, from its page in New app › Templates with Runs on
  the server, while the Git app is made. Its Postgres is a container of its own beside it there (M6b1); once its container
  has an address, the keep-running check deploys it again without a build, which gives it its APP_URL. It answers at its
  own address, an account and a project written through its Postgres are read back after a redeploy (and another
  written), and deleting it leaves nothing of it or its Postgres on the server.
- Whatever fails, the app is stopped and its deploys are cancelled first, so nothing in the rig (its keep-running check,
  a deploy that ends later) makes it again on the server; then it goes, and the server is removed. The sweep (outside
  the rig) runs once the rig is down (run.sh down), when nothing in it can make the app again.
"""
import json
import os
import re
import ssl
import tempfile
import time
import urllib.parse
import urllib.request
from urllib.parse import quote, urlsplit

import pytest

from e2e import given
from e2e.edge import edge_config, sent_to_edge, wait_through_edge
from e2e.net import call, get
from e2e.wait import until
from test_12_commit_statuses import add_domain
from test_16_protect import domains_on
from test_25_down_page import visit_until
from test_29_mcp import make_token, tool
from test_42_commands import add_command, set_release
from test_43_workbench import row as file_row
from test_46_uploads import choose_files, flat

ADDRESS = given.value("PVE_ADDRESS")
TOKEN_ID = given.value("PVE_TOKEN_ID")
SECRET = given.value("PVE_TOKEN_SECRET")
SERVER = "Test server"
VMIDS = range(9000, 9100)
# The token's ID blurred on every page of the scenario, so no screenshot (a failure's) shows it.
BLUR = "#eng-token-id { color: transparent !important; text-shadow: 0 0 10px rgba(230,233,240,.8) !important; }"
# A deploy to the server builds the test app here, ships it and starts it there: a few minutes at most.
DEPLOY = 420
# The test app with a quick health check of its own (M6a2): /sick?on=1 makes it fail, ?on=0 pass again. Its volume as the
# test app's own Dockerfile declares it.
WITH_HEALTHCHECK = """FROM python:3.12-alpine
WORKDIR /app
COPY . .
# gitberth:build-args
RUN python3 /app/build_info.py > /app/build.json
EXPOSE 8080
VOLUME /data
HEALTHCHECK --interval=2s --timeout=2s --retries=2 CMD test ! -f /tmp/sick
CMD ["python3", "-u", "/app/server.py"]
"""

pytestmark = pytest.mark.skipif(not (ADDRESS and TOKEN_ID and SECRET), reason="no test server given on stdin (run.sh test with E2E_STDIN=1)")


def scrub(text):
    """Text for a report: the token's ID and secret never in it, whatever a page said."""
    for value, mark in ((SECRET, "<secret>"), (TOKEN_ID, "<token id>")):
        if value:
            text = text.replace(value, mark)
    return text


# ---- the server, read through its API (read only) ----

def pve(path):
    """A GET of the server's API, with the token (in a header only); its data. TLS isn't checked: it's only read."""
    host = ADDRESS if ":" in ADDRESS else f"{ADDRESS}:8006"
    req = urllib.request.Request(f"https://{host}/api2/json{path}", headers={"Authorization": f"PVEAPIToken={TOKEN_ID}={SECRET}"})
    with urllib.request.urlopen(req, context=ssl._create_unverified_context(), timeout=30) as r:  # noqa: S310 - the test server's own API
        return json.loads(r.read() or b"{}").get("data")


def left_of(slug):
    """What of the app is on the server now: its containers in the range (by host name), their disks, its templates."""
    mine, disks, templates = [], [], []
    for node in [n["node"] for n in pve("/nodes")]:
        mine += [int(c["vmid"]) for c in pve(f"/nodes/{node}/lxc") if int(c["vmid"]) in VMIDS and (c.get("name") or "").startswith(f"gb-{slug}")]
        disks += [c["volid"] for c in pve(f"/nodes/{node}/storage/local-lvm/content") if int(c.get("vmid") or 0) in seen_vmids]
        templates += [c["volid"] for c in pve(f"/nodes/{node}/storage/local/content?content=vztmpl") if f"/gitberth-{slug}-" in c["volid"]]
    return {"containers": mine, "disks": disks, "templates": templates}


# The numbers its containers had, for their disks: only ever ones in the range.
seen_vmids = set()


def remember_vmids(slug):
    for node in [n["node"] for n in pve("/nodes")]:
        seen_vmids.update(int(c["vmid"]) for c in pve(f"/nodes/{node}/lxc") if int(c["vmid"]) in VMIDS and (c.get("name") or "").startswith(f"gb-{slug}"))


# ---- Settings › Engines ----

def blur(page):
    try:
        page.add_style_tag(content=BLUR)
    except Exception:  # noqa: BLE001 - a page between loads takes it from its init script
        pass


def engines(gitberth, page):
    gitberth.open(page, "/settings#engines")
    blur(page)
    section = page.locator("section#engines")
    section.locator("[data-engine='home']").wait_for(timeout=30_000)
    return section


def add_server(gitberth, page):
    """Adds the test server, as its owner does: its certificate, then its token, Check, the picks. Returns its ID."""
    section = engines(gitberth, page)
    section.get_by_role("button", name="Add a Proxmox server").click()
    page.fill("#eng-address", ADDRESS)
    section.get_by_role("button", name="Read its certificate").click()
    section.locator(".gb-engcert").wait_for(timeout=30_000)
    section.get_by_role("button", name="It's my server's").click()
    try:
        page.fill("#eng-token-id", TOKEN_ID)
        page.fill("#eng-secret", SECRET)
    except Exception:  # noqa: BLE001 - never let a value reach a report
        raise AssertionError("Settings › Engines didn't take the token") from None
    section.get_by_role("button", name="Check").click()
    try:
        section.locator(".gb-engok").wait_for(timeout=30_000)
    except Exception:  # noqa: BLE001
        said = scrub(flat(" ".join(section.locator(".gb-banner, .gb-field-error").all_inner_texts())))
        raise AssertionError(f"The server's token wasn't accepted: {said}") from None
    page.select_option("#eng-templates", "local")
    page.select_option("#eng-disks", "local-lvm")
    page.select_option("#eng-bridge", "vmbr0")
    page.fill("#eng-vmid-from", str(VMIDS[0]))
    page.fill("#eng-vmid-to", str(VMIDS[-1]))
    page.fill("#eng-name", SERVER)
    section.get_by_role("button", name="Add the server").click()
    gitberth.snackbar(page, "Added|Saved")
    row = section.locator("[data-engine^='pve-']").filter(has_text=SERVER)
    row.first.wait_for(timeout=30_000)
    return row.first.get_attribute("data-engine")


def remove_server(gitberth, page):
    section = engines(gitberth, page)
    row = section.locator("[data-engine^='pve-']").filter(has_text=SERVER)
    if row.count() == 0:
        return
    row.first.get_by_role("button", name=f"Remove {SERVER}").click()
    dialog = page.locator(".mud-dialog")
    dialog.wait_for()
    dialog.get_by_role("button", name="Remove").click()
    gitberth.snackbar(page, "Removed")
    row.first.wait_for(state="detached", timeout=30_000)


# ---- the app ----

def own_address(page, key, gitberth):
    """Its own address on the LAN, as its page's hero says it (the web port's): (ip, port)."""
    gitberth.open(page, f"/apps/{key}")
    hero = page.locator("section.gb-hero")

    def said():
        m = re.search(r"\b(\d{1,3}(?:\.\d{1,3}){3}):(\d+)\b", hero.inner_text())
        return (m.group(1), int(m.group(2))) if m else None

    return until(said, 90, "its own address on the LAN in its page's hero", interval=2, seen=lambda: flat(hero.inner_text()))


def app_state(gitberth, page, key):
    """Its state in the Apps list, as its row's pill says it (Healthy, Running…); None while it isn't listed."""
    gitberth.open(page, "/apps")
    row = page.locator(".gb-alist .gb-arow").filter(has=page.locator(f"a.gb-arow-title[href='apps/{key}']"))
    try:
        row.first.wait_for(timeout=15_000)
    except Exception:  # noqa: BLE001 - polled
        return None
    return flat(row.first.locator(".gb-c-st").inner_text())


def tile(gitberth, page, path):
    """The Apps tile at the top of a page (the Apps list's strip, the dashboard's figures): "3 running of 12"."""
    gitberth.open(page, path)
    first = page.locator(".gb-hs").first
    first.wait_for(timeout=30_000)
    m = re.search(r"(\d+) running of (\d+)", flat(first.inner_text()))
    return (int(m.group(1)), int(m.group(2))) if m else None


def sick(url, on):
    """The test app's health check made to fail (or pass again); False while it doesn't answer (restarting)."""
    try:
        return call("POST", f"{url}/sick?on={1 if on else 0}", b"", {}, timeout=5)[0] == 200
    except OSError:
        return False


def restarted(gitberth, app_id):
    """Whether its Activity says Gitberth restarted it on its server because its health check failed."""
    rows = gitberth.db.query("SELECT Text FROM ActivityEntries WHERE AppId = ? AND Kind = 'Restarted'", app_id)
    return any(r["Text"].startswith(f"Restarted by Gitberth on {SERVER}: its health check said it was unhealthy") for r in rows)


def stop_app(gitberth, page, key, name):
    """Its page's Stop, answered: it's meant to stay stopped from then on, so nothing starts it again. Only while it runs
    (its page offers Start otherwise, and nothing runs to be stopped). Waits for its row to say so, not for the stop."""
    gitberth.open(page, f"/apps/{key}")
    actions = page.locator(".gb-hero-actions")
    actions.get_by_role("button", name="Deploy").first.wait_for(timeout=30_000)
    stop = actions.get_by_role("button", name=f"Stop {name}")
    if stop.count() == 0:
        return
    stop.click()
    gitberth.confirm(page, "Stop")
    until(lambda: gitberth.db.app(name)["DesiredState"] == "Stopped", 30, f"{name} to be meant to stay stopped")


def cancel_deploys(gitberth, page, app_id):
    """Each of its deploys still queued or under way, cancelled from its own page."""
    for d in gitberth.db.query("SELECT Id FROM Deployments WHERE AppId = ? AND Status IN ('Queued','Cloning','Building','Starting')", app_id):
        gitberth.open(page, f"/apps/{app_id}/deployments/{d['Id']}")
        cancel = page.get_by_role("button", name="Cancel", exact=True)
        if cancel.count():
            cancel.click()
            gitberth.snackbar(page, "Cancelling the deploy|already finished")


def clean_up(gitberth, page, name, key, server, others=()):
    """The scenario's end, whatever happened. Each app (the Git app, and the others: the template's) is stopped and its
    deploys cancelled first, so nothing in the rig (its keep-running check, a deploy that ends later) makes it again on the
    server; then it's deleted with its volumes (a deletion waits for a deploy still under way), and the server is removed.
    Each step is tried whatever the one before did; one that fails is said, never its page's text."""
    steps = []
    for n, k in [(name, key), *others]:
        row = gitberth.db.app(n)
        if row is not None:
            steps += [
                (f"stop {n}", lambda n=n, k=k: stop_app(gitberth, page, k, n)),
                (f"cancel the deploys of {n}", lambda row=row: cancel_deploys(gitberth, page, row["Id"])),
                (f"wait for the deploys of {n}", lambda row=row: gitberth.wait_idle(row["Id"], timeout=120)),
                (f"delete {n}", lambda k=k: delete_app(gitberth, page, k)),
            ]
    if server is not None or gitberth.db.one("SELECT COUNT(*) AS n FROM Engines")["n"] > 0:
        steps.append(("remove the server from Settings › Engines", lambda: remove_server(gitberth, page)))
    for what, step in steps:
        try:
            step()
        except Exception as e:  # noqa: BLE001 - cleaning up never hides the scenario's own failure
            print(f"[e2e] couldn't {what}: {type(e).__name__}")


def delete_app(gitberth, page, key):
    """Settings › Remove, with its volumes on the server (which an app there is deleted only with)."""
    gitberth.open(page, f"/apps/{key}/settings")
    page.locator("#sec-remove").get_by_role("button", name=re.compile("^Remove")).click()
    dialog = page.locator(".mud-dialog")
    dialog.wait_for()
    said = flat(dialog.inner_text())
    if dialog.get_by_text("Also delete its volumes on its server").count():
        dialog.get_by_text("Also delete its volumes on its server").click()
    dialog.get_by_role("button", name="Delete app").click()
    page.wait_for_url(lambda u: urlsplit(u).path == "/apps", timeout=120_000)
    return said


def install_template(gitberth, page, template, name, server):
    """New app › Templates, the template's page: its name, Runs on the server, Install (its first deploy starts)."""
    gitberth.open(page, f"/apps/new?template={template}")
    page.locator("#gb-tpl-appname").wait_for(timeout=60_000)
    page.locator("#gb-tpl-appname").fill(name)
    choice = page.locator(f".gb-runson-choice[data-server='{server}']")
    choice.click()
    until(lambda: choice.get_attribute("aria-checked") == "true", 10, "the server to be picked in Runs on")
    body = page.locator(".gb-tpl-page")
    until(lambda: f"as an app called {name}, its container at its own address" in flat(body.inner_text()), 30, "the template's page to plan it on the server",
          seen=lambda: flat(body.inner_text())[-800:])
    page.get_by_role("button", name=re.compile("^Install ")).click()
    page.wait_for_url(re.compile(r"/apps/\d+/deployments/\d+$"), timeout=120_000)


def vikunja(base, method, path, body=None, token=None):
    """Vikunja's API at its own address: (status, its JSON or text)."""
    headers = {"Authorization": f"Bearer {token}"} if token else {}
    status, _, text = call(method, f"{base}/api/v1{path}", body, headers, timeout=30)
    try:
        return status, json.loads(text)
    except ValueError:
        return status, text


def test_an_app_on_a_proxmox_server_from_new_app_to_its_deletion(page, new_page, gitberth, github, cloudflare, uniq):
    page.context.add_init_script(f"document.addEventListener('DOMContentLoaded', () => {{ const s = document.createElement('style'); s.textContent = {json.dumps(BLUR)}; document.head.appendChild(s); }});")
    name = uniq("gbe2e")
    key = f"gb-{name}"
    tasks = uniq("gbe2e")
    tasks_key = f"gb-{tasks}"
    server = None
    try:
        server = add_server(gitberth, page)

        # ---- A template with one service, Runs on the server (M6b2): its first deploys go on while the Git app is made.
        install_template(gitberth, page, "vikunja", tasks, server)

        # ---- New app › Git repository, Runs on the server: built here, shipped there, started.
        repo = github.create_repo(uniq("srv"), files={"Dockerfile": WITH_HEALTHCHECK})
        gitberth.open(page, "/apps/new?url=" + quote(repo.url, safe=""))
        page.locator("#git-name").wait_for(timeout=180_000)
        page.locator("#git-name").fill(name)
        choice = page.locator(f".gb-runson-choice[data-server='{server}']")
        choice.click()
        until(lambda: choice.get_attribute("aria-checked") == "true", 10, "the server to be picked in Runs on")
        # Its ports are its own address's: no host port to pick.
        assert page.locator(".gb-ptbl--server").count() == 1, flat(page.locator("main").inner_text())[:600]
        page.get_by_role("button", name="Create and deploy").click()
        page.wait_for_url(re.compile(rf"/apps/{re.escape(key)}$"), timeout=120_000)
        app = gitberth.app(name)
        assert gitberth.db.app(name)["EngineId"] == server
        first = gitberth.wait_deploy(app.id, timeout=DEPLOY)
        remember_vmids(name)

        # ---- It answers at its own address on the LAN.
        ip, port = own_address(page, key, gitberth)
        url = f"http://{ip}:{port}"
        assert gitberth.wait_answers(url, "/", timeout=90)["app"] == "gbe2e-testapp"
        assert [v["Target"] for v in gitberth.db.volumes(app.id)] == ["/data"], gitberth.db.volumes(app.id)

        # ---- Watching it there (M6a2): its health in Apps, from its agent; the dashboard counts what Apps does.
        until(lambda: (app_state(gitberth, page, key) or "").startswith("Healthy"), 60, "its row in Apps to say Healthy", interval=2,
              seen=lambda: app_state(gitberth, page, key))
        def same_tiles():
            listed, shown = tile(gitberth, page, "/apps"), tile(gitberth, page, "/")
            return shown if shown is not None and shown == listed else None

        until(same_tiles, 30, "the dashboard's Apps tile to count what Apps does", interval=2)
        lead = flat(page.locator(".gb-lead").inner_text())
        assert "and on Proxmox" in lead, lead

        # ---- Its logs show its output, from its agent there.
        gitberth.open(page, f"/apps/{key}/logs")
        main = page.locator("main")
        until(lambda: "gbe2e test app listening on :8080" in main.inner_text(), 90, "the app's output in its Logs", interval=2,
              seen=lambda: flat(main.inner_text())[-600:])

        # ---- Its terminal runs a command in its container there.
        gitberth.open(page, f"/apps/{key}/terminal")
        card = page.locator("#gb-terminal-card")
        card.get_by_role("button", name="Connect", exact=True).click()
        until(lambda: "connected" in flat(card.locator(".gb-card-sub").inner_text()), 60, "the terminal to connect", seen=lambda: flat(card.inner_text()))
        page.locator("#gb-term").click()
        page.keyboard.type("echo hi-$((6*7)) && hostname")
        page.keyboard.press("Enter")
        rows = page.locator("#gb-term .xterm-rows")
        until(lambda: "hi-42" in rows.inner_text(), 60, "the command's output in the terminal", seen=lambda: rows.inner_text())
        assert key in rows.inner_text(), rows.inner_text()
        card.get_by_role("button", name="Disconnect").click()

        # ---- Its Files tab writes a file into its volume, which the app reads.
        gitberth.open(page, f"/apps/{key}/files")
        page.locator("#gb-files-card").wait_for(timeout=60_000)
        assert "/data" in page.locator("#gb-files-mount").inner_text()
        page.locator("#gb-files-card .gb-files-empty, #gb-files-card .gb-files-row[data-name]").first.wait_for(timeout=120_000)
        upload = os.path.join(tempfile.mkdtemp(prefix="gbe2e-server-"), "hello.txt")
        with open(upload, "w", encoding="utf-8") as f:
            f.write(f"hello from {name}\n")
        choose_files(page, page.locator("#gb-files-zone").get_by_role("button", name="Choose files"), upload, timeout=120_000)
        file_row(page, "hello.txt").wait_for(timeout=120_000)
        until(lambda: get(f"{url}/file?path=/data/hello.txt")[1] == f"hello from {name}\n", 30, "the app to read the uploaded file",
              seen=lambda: get(f"{url}/file?path=/data/hello.txt"))

        zone = f"{uniq('sv')}.test"
        host = f"app.{zone}"
        cloudflare.zone(zone)
        with domains_on(gitberth, new_page, cloudflare, cloudflare.settings_token()):
            # ---- A domain routes to it through the tunnel and Gitberth's edge, at its own address.
            add_domain(gitberth, page, app, host)
            wait_through_edge(cloudflare, host)
            visit_until(cloudflare, f"https://{host}/", lambda r: r.get("status") == 200 and "gbe2e-testapp" in (r.get("body") or "") and sent_to_edge(r),
                        "the domain to reach the app on the server through Gitberth's edge")
            # The edge's server for it proxies to its own address there, and nothing of it is published on this host for it.
            assert f"server {ip}:{port};" in edge_config(), edge_config()
            assert [p["HostPort"] for p in gitberth.db.ports(app.id)] == [None], gitberth.db.ports(app.id)
            assert "published as Host only" not in page.locator("section[aria-labelledby='gb-domains-title']").inner_text()

            # ---- What it runs besides its app (M6a1): a release command, a config file and a scheduled command, set before
            # its redeploy.
            set_release(gitberth, page, app, f"echo release-{name} > /data/released && echo wrote the release marker")
            section = page.locator("#sec-configs")
            section.get_by_role("button", name="Add config file").click()
            section.locator("#cfg-path").fill("/etc/gbe2e/config.txt")
            section.locator("#cfg-mode").fill("600")
            section.locator("#cfg-content").fill(f"config for {name}\n")
            section.locator("#gb-cfg-editor").get_by_role("button", name="Add config file").click()
            said = flat(gitberth.snackbar(page, r"^Added /etc/gbe2e/config\.txt"))
            assert "next deploy puts it in its container" in said, said
            gitberth.open(page, f"/apps/{key}")
            add_command(gitberth, page, "Report", "cat /data/released /etc/gbe2e/config.txt && ls -l /etc/gbe2e/config.txt")

            # ---- A redeploy keeps its address and the file in its volume; its release command runs in the new container.
            deployment = gitberth.deploy(page, app)
            assert deployment > first["Id"]
            gitberth.wait_deploy(app.id, after=first["Id"], timeout=DEPLOY)
            remember_vmids(name)
            log = gitberth.deploy_log(deployment)
            assert "Running the release command in the new container, before its app starts" in log and "wrote the release marker" in log, log[-3000:]
            assert "The release command finished (exit code 0)" in log, log[-3000:]
            assert "Its config files, in the image as files of their own: /etc/gbe2e/config.txt (0600)." in log, log[-3000:]
            assert f"config for {name}" not in log
            assert own_address(page, key, gitberth) == (ip, port)
            until(lambda: get(f"{url}/file?path=/data/hello.txt")[1] == f"hello from {name}\n", 60, "the file to be there after the redeploy",
                  seen=lambda: get(f"{url}/file?path=/data/hello.txt"))
            assert get(f"{url}/file?path=/data/released")[1] == f"release-{name}\n", get(f"{url}/file?path=/data/released")
            assert get(f"{url}/file?path=/etc/gbe2e/config.txt")[1] == f"config for {name}\n", get(f"{url}/file?path=/etc/gbe2e/config.txt")
            visit_until(cloudflare, f"https://{host}/", lambda r: r.get("status") == 200, "the domain to reach the redeployed app")

            # ---- Run now runs the scheduled command in its running container there, through its agent.
            gitberth.open(page, f"/apps/{key}")
            job = page.locator(".gb-jobrow[data-job='Report']")
            job.get_by_role("button", name="Run now").click()
            output = page.locator("pre.gb-output[id^='job-output-']")
            until(lambda: f"release-{name}" in output.inner_text() and f"config for {name}" in output.inner_text(), 60, "Run now's output on the card",
                  seen=lambda: output.all_inner_texts())
            assert "-rw-------" in output.inner_text(), output.inner_text()
            until(lambda: "Succeeded" in flat(job.inner_text()), 30, "the card to say Report succeeded", seen=lambda: flat(job.inner_text()))

            # ---- Its logs since a time, through the API, from its agent there.
            token, _ = make_token(gitberth, page, uniq("srvlogs"), "Read")
            failed, logs = tool(gitberth, token, "get_app_logs", {"app": key, "since": "10m"})
            assert not failed and any("gbe2e test app listening" in line for line in logs["lines"]), logs

            # ---- Its check failing: restarted through its server (M6a2), said in its Activity; Healthy again once it passes.
            until(lambda: sick(url, True), 30, "the app to take /sick?on=1", interval=1)
            until(lambda: restarted(gitberth, app.id), 90, "Gitberth to restart it on the server for its health check", interval=2,
                  seen=lambda: app_state(gitberth, page, key))
            until(lambda: get(f"{url}/")[0] == 200, 90, "the app to answer again after its restart", interval=2)
            until(lambda: sick(url, False), 60, "the app to take /sick?on=0 (a second restart may be under way)", interval=1)
            until(lambda: (app_state(gitberth, page, key) or "").startswith("Healthy"), 60, "its row in Apps to say Healthy again", interval=2,
                  seen=lambda: app_state(gitberth, page, key))

            # ---- Deleted with its volumes: nothing of it is left on the server.
            said = delete_app(gitberth, page, key)
            assert "data in its volumes goes with them for good" in said, said
            gitberth.wait_app(name, gone=True, timeout=60)
        left = until(lambda: (lambda l: l if not any(l.values()) else None)(left_of(name)), 120, "nothing of the app left on the server",
                     interval=3, seen=lambda: left_of(name))
        assert left == {"containers": [], "disks": [], "templates": []}

        # ---- The template's app there (M6b2): its first deploy made its Postgres beside it (M6b1), then the keep-running
        # check deployed it again without a build once its container had an address, which its APP_URL says since.
        tasks_id = gitberth.app(tasks).id
        made = until(lambda: gitberth.db.one("SELECT * FROM Deployments WHERE AppId = ? AND Trigger = 'Created' AND Status IN ('Succeeded','Failed','Cancelled','RolledBack')",
                                             tasks_id), DEPLOY, "the template's first deploy to end", interval=1)
        remember_vmids(tasks)
        assert made["Status"] == "Succeeded", f"{made['Error']}\n{gitberth.deploy_log(made['Id'], tail=40)}"
        assert f"Making its Postgres on {SERVER}" in gitberth.deploy_log(made["Id"])
        told = until(lambda: gitberth.db.one("SELECT * FROM Deployments WHERE AppId = ? AND Id > ? AND Trigger = 'ConfigChange' AND Status = 'Succeeded'",
                                             tasks_id, made["Id"]), 180, "the keep-running check's deploy that gives it its address", interval=1,
                     seen=lambda: [{k: x[k] for k in ("Id", "Trigger", "Status", "Error")} for x in gitberth.db.deployments(tasks_id)[:3]])
        tip, tport = own_address(page, tasks_key, gitberth)
        assert tport == 3456, (tip, tport)
        assert f"APP_URL=http://{tip}:3456" in gitberth.deploy_log(told["Id"]), gitberth.deploy_log(told["Id"], tail=40)
        base = f"http://{tip}:{tport}"
        until(lambda: get(f"{base}/api/v1/info")[0] == 200, 90, "Vikunja to answer at its own address", interval=2, seen=lambda: get(f"{base}/api/v1/info"))

        # ---- It writes through its Postgres there (an account, a project), reads it back after a redeploy, and writes again.
        account = {"username": "gbe2e", "email": "gbe2e@example.test", "password": f"pw-{uniq('gbe2e')}"}
        status, said = vikunja(base, "POST", "/register", account)
        assert status == 200, (status, said)
        status, said = vikunja(base, "POST", "/login", {"username": account["username"], "password": account["password"]})
        assert status == 200 and said.get("token"), (status, said)
        status, said = vikunja(base, "PUT", "/projects", {"title": f"before-{tasks}"}, token=said["token"])
        assert status in (200, 201), (status, said)
        redeploy = gitberth.deploy(page, gitberth.app(tasks))
        assert redeploy > told["Id"]
        gitberth.wait_deploy(tasks_id, after=told["Id"], timeout=DEPLOY)
        remember_vmids(tasks)
        assert own_address(page, tasks_key, gitberth) == (tip, tport)
        login = until(lambda: (lambda r: r if r[0] == 200 else None)(vikunja(base, "POST", "/login", {"username": account["username"], "password": account["password"]})),
                      90, "its account to sign in after the redeploy", interval=2)
        token = login[1]["token"]
        status, said = vikunja(base, "PUT", "/projects", {"title": f"after-{tasks}"}, token=token)
        assert status in (200, 201), (status, said)
        status, projects = vikunja(base, "GET", "/projects", token=token)
        titles = [p.get("title") for p in projects] if status == 200 else projects
        assert f"before-{tasks}" in titles and f"after-{tasks}" in titles, titles

        # ---- Deleted with its volumes: nothing of it or its Postgres is left on the server.
        delete_app(gitberth, page, tasks_key)
        gitberth.wait_app(tasks, gone=True, timeout=60)
        left = until(lambda: (lambda l: l if not any(l.values()) else None)(left_of(tasks)), 120, "nothing of the template's app left on the server",
                     interval=3, seen=lambda: left_of(tasks))
        assert left == {"containers": [], "disks": [], "templates": []}
    finally:
        # Whatever happened: stopped and their deploys cancelled, then deleted with their volumes, and the server removed.
        clean_up(gitberth, new_page(), name, key, server, others=[(tasks, tasks_key)])
