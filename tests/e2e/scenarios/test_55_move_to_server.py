"""Scenario 55: an app from an image on this host, with a volume and a Postgres, moved onto a Proxmox server (Engines, M6e1),
then back to this host (M6e2).

Skipped unless the run is given a test server on its stdin, as test_51 is (run.sh test with E2E_STDIN=1; e2e/given.py).

- The server added in Settings › Engines; this host's Postgres server (Settings › Databases) when the rig has none.
- The rig's test app built once as a Git app here, its image kept, and an app made from that image here (create_app over
  MCP); the Git app goes (its images stay). The image app declares VOLUME /data, and gets a Postgres database here.
- It writes data here: a file in its volume, a row in its database (each through docker exec in the rig's engine).
- Settings › General › Move to a server: the dialog says what happens (the downtime, the new address), Move. Its run
  ends with the app switched to the server; its container here is gone.
- Its file and its row read back there, at its new address (its DATABASE_URL points at its own Postgres there).
- Settings › General › Move…: back to this host, the dialog saying so first. Its run ends with the app switched to this
  host: nothing of it, its Postgres's neither, stays on the server; its file is in its volume here, and its row in a
  database of its own on this host's Postgres server.
- Deleted here with its volumes and its database.
- Whatever happens, the apps are stopped and deleted, and the server is removed. The sweep (outside the rig) runs once
  the rig is down.
"""
import json
import re
import secrets

import pytest

from e2e.engine import docker
from e2e.net import get, get_json
from e2e.wait import until
from test_27_databases import add_database, create_server
from test_29_mcp import make_token, tool
from test_46_uploads import flat
from test_51_server_app import (ADDRESS, BLUR, DEPLOY, SECRET, SERVER, TOKEN_ID, add_server, clean_up, left_of, own_address,
                                remember_vmids)
from test_54_server_backup import psql

pytestmark = pytest.mark.skipif(not (ADDRESS and TOKEN_ID and SECRET), reason="no test server given on stdin (run.sh test with E2E_STDIN=1)")


def here(server, url, sql):
    """SQL run in this host's Postgres server's own container, as the app's role (its URL's, the host made the server's
    own). The URL (its password in it) goes on psql's command line only, and never into a message."""
    local = re.sub(r"@[^/@]+/", "@127.0.0.1:5432/", url, count=1)
    try:
        return docker("exec", server, "psql", "-X", "-q", "-t", "-A", "-v", "ON_ERROR_STOP=1", local, "-c", sql, timeout=60).strip()
    except Exception as e:  # noqa: BLE001 - never let the URL reach a report
        raise AssertionError(f"psql in this host's Postgres server failed ({type(e).__name__})") from None


def test_an_image_app_with_a_volume_and_a_postgres_moves_to_a_proxmox_server_with_its_data(page, gitberth, github, engine, uniq):
    page.context.add_init_script(f"document.addEventListener('DOMContentLoaded', () => {{ const s = document.createElement('style'); s.textContent = {json.dumps(BLUR)}; document.head.appendChild(s); }});")
    name = uniq("gbe2e")
    key = f"gb-{name}"
    source = None
    server = None
    token = None
    try:
        server = add_server(gitberth, page)
        create_server(gitberth, page, engine)

        # ---- The test app's image, built once here by a Git app; an app from that image; the Git app goes, its image stays.
        repo = github.create_repo(uniq("mv"), files={"marker.txt": "moved"})
        built = gitberth.create_git_app(page, repo.url)
        source = built.slug
        gitberth.wait_deploy(built.id, timeout=DEPLOY)
        image = gitberth.db.app_by_id(built.id)["CurrentImage"]
        assert image, "the Git app has no image"
        token, _ = make_token(gitberth, page, uniq("mv"), "Admin")
        error, made = tool(gitberth, token, "create_app", {"source": "image", "image": image, "name": name, "wait": True}, timeout=300)
        assert not error, made
        error, said = tool(gitberth, token, "delete_app", {"app": f"gb-{source}", "confirm": built.name}, timeout=120)
        assert not error, said
        gitberth.wait_app(source, gone=True)
        source = None
        app = gitberth.app(name)
        container = gitberth.db.app_by_id(app.id)["Container"] or key
        assert gitberth.db.app_by_id(app.id)["EngineId"] is None

        # ---- A Postgres database here, and its data: a file in its volume, a row in its database.
        assert add_database(gitberth, page, app).startswith("Added"), "its database wasn't added"
        until(lambda: "DATABASE_URL" in engine.env(container) and engine.running(container), 180, "its container to have its database")
        [pg] = gitberth.db.query("SELECT Server FROM ManagedDatabases WHERE AppId = ?", app.id)
        marker = f"marker-{secrets.token_hex(4)}"
        docker("exec", container, "sh", "-c", f"printf %s {marker} > /data/m6e.txt", timeout=60)
        row = f"row-{secrets.token_hex(4)}"
        here(pg["Server"], engine.env(container)["DATABASE_URL"], f"CREATE TABLE notes (t text); INSERT INTO notes VALUES ('{row}');")

        # ---- Settings › General › Move to a server: what happens is said first, then it moves.
        gitberth.open(page, f"/apps/{key}/settings")
        general = page.locator("#sec-general")
        general.get_by_role("button", name="Move to a server").click()
        dialog = page.locator(".mud-dialog")
        dialog.get_by_role("button", name=re.compile("^Move to ")).wait_for(timeout=30_000)
        told = flat(dialog.inner_text())
        assert "is down while its data is copied" in told and "its own address on your LAN" in told, told
        assert "Postgres database" in told, told
        move = dialog.get_by_role("button", name=re.compile("^Move to "))
        until(move.is_enabled, 30, "Move to be offered", seen=lambda: flat(dialog.inner_text()))
        move.click()
        page.wait_for_url(re.compile(rf"/apps/{app.id}/deployments/\d+$"), timeout=60_000)
        def moved():
            # Switched to the server; or its run ended without that (said at once, with why).
            if gitberth.db.app_by_id(app.id)["EngineId"] == server:
                return "moved"
            last = gitberth.db.query("SELECT Status, Error FROM Deployments WHERE AppId = ? ORDER BY Id DESC LIMIT 1", app.id)
            return f"not moved: {last[0]['Error']}" if last and last[0]["Status"] in ("Failed", "Cancelled", "RolledBack") else None

        state = until(moved, DEPLOY, "the app to run on the server", interval=3,
                      seen=lambda: gitberth.db.query("SELECT Status, Error FROM Deployments WHERE AppId = ? ORDER BY Id DESC LIMIT 1", app.id))
        assert state == "moved", state
        remember_vmids(name)
        until(lambda: not engine.exists(container), 60, "its container here to go")
        # Said once what it had here is gone (its database here too): its Activity names where it went and its address.
        moved = until(lambda: gitberth.db.query("SELECT Text FROM ActivityEntries WHERE AppId = ? AND Text LIKE 'Moved from this host to %'", app.id), 60,
                      "its Activity to say it moved")
        assert f"to {SERVER}" in moved[0]["Text"], moved[0]["Text"]

        # ---- Its data there, at its new address.
        ip, port = own_address(page, key, gitberth)
        base = f"http://{ip}:{port}"
        gitberth.wait_answers(base, "/", timeout=120)
        assert get(f"{base}/file?path=/data/m6e.txt") == (200, marker), get(f"{base}/file?path=/data/m6e.txt")
        url = until(lambda: get_json(f"{base}/env").get("DATABASE_URL"), 60, "its DATABASE_URL there")
        # psql runs in a throwaway container in the rig's engine, which reaches only the LAN: a URL still naming this host's
        # Postgres server wouldn't answer.
        assert psql(url, "SELECT t FROM notes") == row, "its row didn't come with it"

        # ---- Settings › General › Move…: back to this host, its data with it.
        gitberth.open(page, f"/apps/{key}/settings")
        general = page.locator("#sec-general")
        general.get_by_role("button", name="Move…").click()
        dialog = page.locator(".mud-dialog")
        back = dialog.get_by_role("button", name="Move to this host")
        back.wait_for(timeout=30_000)
        told = flat(dialog.inner_text())
        assert "is down while its data is copied" in told and "this host's address again" in told, told
        assert "Postgres database becomes a database of its own on this host's Postgres server" in told, told
        until(back.is_enabled, 30, "Move to this host to be offered", seen=lambda: flat(dialog.inner_text()))
        back.click()
        page.wait_for_url(re.compile(rf"/apps/{app.id}/deployments/\d+$"), timeout=60_000)

        def home():
            # Switched to this host; or its run ended without that (said at once, with why).
            if gitberth.db.app_by_id(app.id)["EngineId"] is None:
                return "home"
            last = gitberth.db.query("SELECT Status, Error FROM Deployments WHERE AppId = ? ORDER BY Id DESC LIMIT 1", app.id)
            return f"not moved: {last[0]['Error']}" if last and last[0]["Status"] in ("Failed", "Cancelled", "RolledBack") else None

        state = until(home, DEPLOY, "the app to run on this host again", interval=3,
                      seen=lambda: gitberth.db.query("SELECT Status, Error FROM Deployments WHERE AppId = ? ORDER BY Id DESC LIMIT 1", app.id))
        assert state == "home", state
        until(lambda: not any(left_of(name).values()), 120, "the app and its Postgres to leave the server", interval=3, seen=lambda: left_of(name))
        back_said = until(lambda: gitberth.db.query("SELECT Text FROM ActivityEntries WHERE AppId = ? AND Text LIKE 'Moved from % to this host%'", app.id), 60,
                          "its Activity to say it moved back")
        assert f"from {SERVER}" in back_said[0]["Text"], back_said[0]["Text"]

        # ---- Its data here again: its file in its volume, its row in a database of its own on this host's Postgres server.
        until(lambda: engine.running(container), 120, "its container here to run")
        assert docker("exec", container, "cat", "/data/m6e.txt", timeout=60).strip() == marker, "its file didn't come back with it"
        [pg2] = gitberth.db.query("SELECT Server FROM ManagedDatabases WHERE AppId = ?", app.id)
        assert pg2["Server"] == pg["Server"], pg2
        assert here(pg2["Server"], engine.env(container)["DATABASE_URL"], "SELECT t FROM notes") == row, "its row didn't come back with it"
        assert gitberth.db.app_by_id(app.id)["EngineId"] is None

        # ---- Deleted here with its volumes and its database.
        error, said = tool(gitberth, token, "delete_app", {"app": key, "confirm": name, "remove_volumes": True, "remove_databases": True}, timeout=180)
        assert not error, said
        gitberth.wait_app(name, gone=True)
    finally:
        # Still on this host (the move didn't happen): deleted through the API, as its page's buttons differ there.
        row = gitberth.db.app(name)
        if row is not None and row["EngineId"] is None and token:
            try:
                tool(gitberth, token, "delete_app", {"app": key, "confirm": row["Name"], "remove_volumes": True, "remove_databases": True}, timeout=180)
            except Exception as e:  # noqa: BLE001 - cleaning up never hides the scenario's own failure
                print(f"[e2e] couldn't delete {name} here: {type(e).__name__}")
        others = [(source, f"gb-{source}")] if source else []
        clean_up(gitberth, page, name, key, server, others=others)
