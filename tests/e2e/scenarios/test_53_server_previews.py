"""Scenario 53: a branch preview of an app on a Proxmox server (Engines, M6c).

Skipped unless the run is given a test server on its stdin, as test_51 is (run.sh test with E2E_STDIN=1; e2e/given.py).

- The server added in Settings › Engines; a Git app made in New app with Runs on the server, deployed there.
- Previews set to "Pull requests and branches": a new branch with a commit gets a preview, an app on the same server
  (its EngineId), deployed there in a container of its own: its own card, at its own address, which answers with the
  branch's code while production answers with its own. The parent's Previews tab lists it at that address.
- Deleting the branch removes it: its container, its disks and its templates leave the server (read through the API,
  read only), while production keeps running.
- Whatever happens, the app is stopped, its deploys cancelled and it's deleted with its volumes (its previews with it),
  and the server is removed. The sweep (outside the rig) runs once the rig is down.
"""
import json
import re
from urllib.parse import quote

import pytest

from e2e.wait import until
from test_46_uploads import flat
from test_51_server_app import (ADDRESS, BLUR, DEPLOY, SECRET, TOKEN_ID, add_server, clean_up, left_of, own_address,
                                remember_vmids)

pytestmark = pytest.mark.skipif(not (ADDRESS and TOKEN_ID and SECRET), reason="no test server given on stdin (run.sh test with E2E_STDIN=1)")


def test_a_branch_preview_of_an_app_on_a_proxmox_server(page, gitberth, github, uniq):
    page.context.add_init_script(f"document.addEventListener('DOMContentLoaded', () => {{ const s = document.createElement('style'); s.textContent = {json.dumps(BLUR)}; document.head.appendChild(s); }});")
    name = uniq("gbe2e")
    key = f"gb-{name}"
    server = None
    try:
        server = add_server(gitberth, page)

        # ---- The app, Runs on the server: built here, shipped there, started.
        repo = github.create_repo(uniq("spv"), files={"marker.txt": "production"})
        gitberth.open(page, "/apps/new?url=" + quote(repo.url, safe=""))
        page.locator("#git-name").wait_for(timeout=180_000)
        page.locator("#git-name").fill(name)
        choice = page.locator(f".gb-runson-choice[data-server='{server}']")
        choice.click()
        until(lambda: choice.get_attribute("aria-checked") == "true", 10, "the server to be picked in Runs on")
        page.get_by_role("button", name="Create and deploy").click()
        page.wait_for_url(re.compile(rf"/apps/{re.escape(key)}$"), timeout=120_000)
        app = gitberth.app(name)
        gitberth.wait_deploy(app.id, timeout=DEPLOY)
        ip, port = own_address(page, key, gitberth)
        production = f"http://{ip}:{port}"
        assert gitberth.wait_answers(production, "/", timeout=90)["marker"] == "production"

        # ---- Previews on, from its Settings: the branches there then aren't built.
        before = github.s.seq()
        said = gitberth.set_previews(page, app, mode="Pull requests and branches")
        assert "Saved" in said, said
        repo.wait_pulls_listed(since=before, timeout=90)

        # ---- A new branch with a commit gets a preview on the same server, in a container of its own.
        sha = repo.commit({"marker.txt": "feature one"}, branch="feature", base="main", message="Work on feature")["sha"]
        preview = gitberth.wait_preview(app.id, branch="feature", timeout=90)
        slug = preview["Slug"]
        assert slug == f"{name}-feature", slug
        assert preview["EngineId"] == server, preview["EngineId"]
        deploy = gitberth.wait_deploy(preview["Id"], timeout=DEPLOY)
        assert deploy["CommitSha"] == sha
        # Its containers' numbers, for their disks (left_of reads the disks of every number remembered: the preview's only).
        remember_vmids(slug)
        mine = gitberth.db.app(slug)
        assert mine["LanMac"] and mine["LanMac"] != gitberth.db.app(name)["LanMac"], (mine["LanMac"], gitberth.db.app(name)["LanMac"])
        # Its web port is its own address's: nothing published on this host.
        assert [p["HostPort"] for p in gitberth.db.ports(preview["Id"])] == [None], gitberth.db.ports(preview["Id"])
        pip, pport = own_address(page, f"gb-{slug}", gitberth)
        assert pip != ip, (pip, ip)
        url = f"http://{pip}:{pport}"
        assert gitberth.wait_answers(url, "/", timeout=90)["marker"] == "feature one"
        assert gitberth.wait_answers(production, "/", timeout=30)["marker"] == "production"
        assert left_of(slug)["containers"], left_of(slug)

        # On the parent's Previews tab: Ready, at its own address.
        gitberth.open(page, f"/apps/{key}/previews")
        row = page.locator(".gb-drow", has_text="feature")
        row.wait_for(timeout=30_000)
        until(lambda: "Ready" in row.inner_text() and f"{pip}:{pport}" in row.inner_text(), 60, "the preview's row to say Ready at its own address",
              seen=lambda: flat(row.inner_text()))

        # ---- Deleting the branch removes it, and nothing of it stays on the server.
        repo.delete_branch("feature")
        gitberth.wait_no_preview(app.id, branch="feature", timeout=90)
        until(lambda: not any(left_of(slug).values()), 60, "the preview's containers, disks and templates to leave the server", interval=3,
              seen=lambda: left_of(slug))
        assert gitberth.wait_answers(production, "/", timeout=30)["marker"] == "production"
    finally:
        clean_up(gitberth, page, name, key, server)
