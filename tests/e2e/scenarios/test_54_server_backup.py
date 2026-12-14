"""Scenario 54: an app on a Proxmox server saved with its data, deleted, and restored onto its server (Engines, M6d1).

Skipped unless the run is given a test server on its stdin, as test_51 is (run.sh test with E2E_STDIN=1; e2e/given.py).

- The server added in Settings › Engines; a Git app made in New app with Runs on the server (its Dockerfile declares
  VOLUME /data), deployed there; a Postgres of its own added (a container beside it there, made by the deploy that follows).
- It writes data: a file in its volume (the test app's POST /file), and a row in its Postgres (psql from a throwaway
  container here, at the address its DATABASE_URL names; the URL is never printed).
- Settings › Save and restore saves it alone (with Gitberth's data): its row in the save list says it's on the server, and
  the save says nothing about anything it couldn't read.
- It's deleted with its volumes: nothing of it, its Postgres's neither, stays on the server.
- Restore from a file, the app picked: its row says it comes back on the server; the restore's deploy makes its
  containers there again and puts the data back before they start. The file and the row read back.
- Its data changed, then Replace from the same file (M6d2): what it had there is set aside, stopped, until the restored
  app has passed its checks, then goes; the saved file and row are back, and nothing is left aside on the server.
- Whatever happens, the app is stopped, its deploys cancelled and it's deleted with its volumes, the uploaded file is
  removed, and the server is removed. The sweep (outside the rig) runs once the rig is down.
"""
import json
import re
import secrets
import shutil
import tempfile
from urllib.parse import quote

import pytest

from e2e.engine import docker
from e2e.net import call, get, get_json
from e2e.wait import until
from test_27_databases import add_database
from test_40_save_restore import remove_uploaded, restore_picked, save_backup
from test_46_uploads import flat
from test_51_server_app import (ADDRESS, BLUR, DEPLOY, SECRET, SERVER, TOKEN_ID, VMIDS, add_server, clean_up, delete_app, left_of,
                                own_address, pve, remember_vmids)

pytestmark = pytest.mark.skipif(not (ADDRESS and TOKEN_ID and SECRET), reason="no test server given on stdin (run.sh test with E2E_STDIN=1)")


def psql(url, sql):
    """SQL run at the app's own Postgres on the server, by psql in a throwaway container here (the image its deploy pulled);
    its output. The URL (its password in it) goes on psql's command line only, and never into a message."""
    try:
        return docker("run", "--rm", "--name", f"gbm6d-psql-{secrets.token_hex(3)}", "--label", "gbe2e.tool=1", "postgres:18",
                      "psql", "-X", "-q", "-t", "-A", "-v", "ON_ERROR_STOP=1", url, "-c", sql, timeout=120).strip()
    except Exception as e:  # noqa: BLE001 - never let the URL reach a report
        raise AssertionError(f"psql at the app's Postgres failed ({type(e).__name__})") from None


def aside_of(slug):
    """The app's containers a Replace set aside that are still on the server (gb-<slug>--aside), by number."""
    return [int(c["vmid"]) for node in [n["node"] for n in pve("/nodes")] for c in pve(f"/nodes/{node}/lxc")
            if int(c["vmid"]) in VMIDS and (c.get("name") or "") == f"gb-{slug}--aside"]


def database_url(base):
    """The app's DATABASE_URL, as its container has it (the test app's /env)."""
    env = until(lambda: get_json(f"{base}/env"), 60, "its environment")
    url = env.get("DATABASE_URL")
    assert url and url.startswith("postgres"), "it has no DATABASE_URL"
    return url


def test_an_app_on_a_proxmox_server_is_saved_with_its_data_and_restored_onto_its_server(page, gitberth, github, uniq):
    page.context.add_init_script(f"document.addEventListener('DOMContentLoaded', () => {{ const s = document.createElement('style'); s.textContent = {json.dumps(BLUR)}; document.head.appendChild(s); }});")
    name = uniq("gbe2e")
    key = f"gb-{name}"
    server = None
    folder = tempfile.mkdtemp(prefix="gbe2e-sbk-")
    try:
        server = add_server(gitberth, page)

        # ---- The app, Runs on the server, with a Postgres of its own there.
        repo = github.create_repo(uniq("sbk"), files={"marker.txt": "saved"})
        gitberth.open(page, "/apps/new?url=" + quote(repo.url, safe=""))
        page.locator("#git-name").wait_for(timeout=180_000)
        page.locator("#git-name").fill(name)
        choice = page.locator(f".gb-runson-choice[data-server='{server}']")
        choice.click()
        until(lambda: choice.get_attribute("aria-checked") == "true", 10, "the server to be picked in Runs on")
        page.get_by_role("button", name="Create and deploy").click()
        page.wait_for_url(re.compile(rf"/apps/{re.escape(key)}$"), timeout=120_000)
        app = gitberth.app(name)
        first = gitberth.wait_deploy(app.id, timeout=DEPLOY)
        said = add_database(gitberth, page, app)
        assert said.startswith("Added a Postgres of its own"), said
        gitberth.wait_deploy(app.id, after=first["Id"], timeout=DEPLOY)
        remember_vmids(name)

        # ---- Its data: a file in its volume, a row in its Postgres.
        ip, port = own_address(page, key, gitberth)
        base = f"http://{ip}:{port}"
        gitberth.wait_answers(base, "/", timeout=90)
        marker = f"marker-{secrets.token_hex(4)}"
        assert call("POST", f"{base}/file?path=/data/m6d.txt", body=marker.encode())[0] == 200
        row = f"row-{secrets.token_hex(4)}"
        psql(database_url(base), f"CREATE TABLE notes (t text); INSERT INTO notes VALUES ('{row}');")

        # ---- Saved alone (with Gitberth's data): its row says where it is, and the save read everything there. (Not with
        # Stop everything: on the rig that stops every container on its engine, the runner's stand-ins too; the unit tests
        # cover a server app stopped and held for such a save.)
        path = save_backup(gitberth, page, folder, {"gitberth", f"app:{app.id}"})
        progress = flat(page.locator("#backup #bk-progress").inner_text())
        assert "isn't in this backup" not in progress and "only its settings" not in progress, progress
        listed = flat(page.locator(f"#backup .gb-bk-list li[data-item='app:{app.id}']").inner_text())
        assert f"on {SERVER}" in listed, listed

        # ---- Deleted with its volumes: nothing of it, or of its Postgres, stays on the server.
        delete_app(gitberth, page, key)
        gitberth.wait_app(name, gone=True)
        until(lambda: not any(left_of(name).values()), 90, "the app and its Postgres to leave the server", interval=3, seen=lambda: left_of(name))

        # ---- Restored onto its server: its row says so, and its data reads back.
        gitberth.open(page, "/settings#backup")
        restore_picked(gitberth, page, path, f"app:{app.id}")
        back = gitberth.wait_app(name, timeout=60)
        assert back["EngineId"] == server, back["EngineId"]
        remember_vmids(name)
        ip2, port2 = own_address(page, key, gitberth)
        base2 = f"http://{ip2}:{port2}"
        gitberth.wait_answers(base2, "/", timeout=120)
        assert get(f"{base2}/file?path=/data/m6d.txt") == (200, marker), get(f"{base2}/file?path=/data/m6d.txt")
        assert psql(database_url(base2), "SELECT t FROM notes") == row, "the row didn't come back"

        # ---- Its data changed since the save, then Replace from the file: what it had there is set aside until the restored
        # app works, then goes; the saved file and row are back, and nothing of it is left aside on the server.
        assert call("POST", f"{base2}/file?path=/data/m6d.txt", body=b"changed after the save")[0] == 200
        psql(database_url(base2), "INSERT INTO notes VALUES ('after the save');")
        restore_picked(gitberth, page, path, f"app:{app.id}", replace=True)
        remember_vmids(name)
        ip3, port3 = own_address(page, key, gitberth)
        base3 = f"http://{ip3}:{port3}"
        gitberth.wait_answers(base3, "/", timeout=120)
        assert get(f"{base3}/file?path=/data/m6d.txt") == (200, marker), get(f"{base3}/file?path=/data/m6d.txt")
        assert psql(database_url(base3), "SELECT t FROM notes") == row, "the replaced app's rows aren't the saved ones"
        assert not aside_of(name), aside_of(name)
    finally:
        try:
            remove_uploaded(gitberth, page)
        except Exception as e:  # noqa: BLE001 - cleaning up never hides the scenario's own failure
            print(f"[e2e] couldn't remove the uploaded file: {type(e).__name__}")
        clean_up(gitberth, page, name, key, server)
        shutil.rmtree(folder, ignore_errors=True)
