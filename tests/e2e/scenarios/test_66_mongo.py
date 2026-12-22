"""Scenario 66: the MongoDB add-on, as complete as Postgres's and MySQL's (B2).

The mongo app (tests/e2e/apps/mongo): MongoDB's Node driver reading and writing the database Gitberth gives it. GET
/check?db=VAR&add=x adds a document, and answers the documents, the databases its user may read, whether it may write
another database, and which of MongoDB's names (MONGODB_URI, MONGO_URL) hold the same URL.

- Settings › Databases sets up a MongoDB server (mongo:8.0, pinned by digest): an app on Gitberth's network with nothing
  published, authentication on, its admin's password a secret variable.
- The app gets a MongoDB database in DATABASE_URL: a user kept in a database of its own with readWrite on it alone
  (mongodb://shop:…@mongodb:27017/shop?authSource=shop), MONGODB_URI and MONGO_URL beside it. Its code writes and reads a
  document, sees only its own database, and can't write another.
- Previews with a copy of production's: a pull request's preview gets its own database holding production's document.
- Saved (the app and the server), the app deleted with its data (its database and user dropped), the app picked back: its
  database comes back with its document, restored as its own user, and the app reads it.
- Import data › Upload a dump: a gzipped mongodump archive of another database, restored as the app's user (Replace
  what's there), its collections renamed into the app's database, what it held kept in a file first.
- Move in from Vercel's stand-in: a project whose DATABASE_URL is a MongoDB "provider" on Gitberth's network, Copy it here
  onto the MongoDB server: its documents copied, named as the old database, and the app comes up reading them.

Left to the unit tests (MongoTests): the URLs and SRV, the scripts and commands and the rights they run with, the config
the tools read their password from, the archive's prelude, the backup's plan, and Move in's choices and rewrites.
"""
import json
import os
import re
import secrets
import urllib.request
from types import SimpleNamespace
from urllib.parse import quote, unquote, urlsplit

import pytest

from e2e import config
from e2e.engine import docker
from e2e.wait import until
from test_02_pull_request_previews import open_pull, own_apps, unique, wait_deployed
from test_27_databases import add_database, flat, open_section

MONGO = "mongodb"
SERVER_SAID = r"MongoDB server|couldn't|failed|Nothing was created|refused"
APP_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "apps", "mongo")


def get_json(url, timeout=30):
    with urllib.request.urlopen(url, timeout=timeout) as r:
        return json.loads(r.read().decode())


def answer(url):
    try:
        return get_json(url, timeout=20)
    except Exception:  # noqa: BLE001 - not up yet
        return None


def check(lan, db="DATABASE_URL", add=None):
    """The app's /check, until it answers without an error."""
    url = f"{lan}/check?db={db}" + (f"&add={quote(add)}" if add else "")
    return until(lambda: (a := answer(url)) and "error" not in a and a, 90, f"the app's /check for {db}", interval=2, seen=lambda: answer(url))


def admin_js(engine, server, script):
    """A mongosh script as the server's admin (its sign-in from its own settings); its output."""
    env = engine.env(server)
    user, password = env["MONGO_INITDB_ROOT_USERNAME"], env["MONGO_INITDB_ROOT_PASSWORD"]
    body = ("const c = new Mongo('mongodb://127.0.0.1:27017/?directConnection=true'); "
            "c.getDB('admin').auth(process.env.U, process.env.P); " + script)
    return engine.exec(server, "mongosh", "--quiet", "--nodb", "--eval", body, env={"U": user, "P": password}).strip()


def create_server(gitberth, page, engine):
    """Settings › Databases › Create a MongoDB server, unless the rig has one already."""
    if engine.exists(MONGO):
        return
    gitberth.open(page, "/settings")
    section = page.locator("#databases")
    section.wait_for()
    until(lambda: section.locator(".gb-skel").count() == 0, 30, "Settings › Databases to load", seen=section.inner_text)
    section.get_by_role("button", name="Create a MongoDB server").click()
    said = flat(gitberth.snackbar(page, SERVER_SAID, timeout=600_000))
    assert said == f"The MongoDB server {MONGO} is ready: new MongoDB databases go on it.", said


def wait_usable(gitberth, page):
    def said():
        gitberth.open(page, "/settings")
        section = page.locator("#databases")
        section.wait_for()
        until(lambda: section.locator(".gb-skel").count() == 0, 30, "Settings › Databases to load", seen=section.inner_text)
        rows = section.locator("[aria-label='MongoDB servers'] [role=listitem]", has_text=MONGO)
        return flat(rows.first.inner_text()) if rows.count() else ""
    until(lambda: "Gitberth uses it" in said(), 120, f"Gitberth to use {MONGO}", interval=3, seen=said)


@pytest.fixture(scope="module")
def mongo_app(gitberth, github, standins):
    with own_apps(gitberth, standins, "mongo") as (page, made):
        repo = github.create_repo(unique("mg"), template="mongo")
        app = made.track(gitberth.create_git_app(page, repo.url))
        gitberth.wait_deploy(app.id, timeout=480)
        lan = gitberth.lan_url(app.id)
        until(lambda: answer(lan + "/") == {"ok": True}, 90, "the mongo app to answer", interval=1)
        yield SimpleNamespace(page=page, app=app, lan=lan, repo=repo)


def test_an_app_gets_a_mongodb_a_preview_copies_it_a_backup_brings_it_back_and_an_archive_goes_in(mongo_app, gitberth, engine, tmp_path):
    from test_40_save_restore import delete_with_data, remove_uploaded, restore_picked, save_backup

    app, page = mongo_app.app, mongo_app.page

    # ---- The server: set up from Settings › Databases, pinned by digest, nothing published, authentication on.
    create_server(gitberth, page, engine)
    server = engine.wait_running(MONGO, timeout=120)
    assert server["Config"]["Image"].startswith("mongo:8.0@sha256:"), server["Config"]["Image"]
    assert not server["HostConfig"].get("PortBindings"), server["HostConfig"].get("PortBindings")
    assert MONGO in (server["NetworkSettings"]["Networks"]["gitberth"]["Aliases"] or []), server["NetworkSettings"]["Networks"]["gitberth"]
    assert engine.env(MONGO)["MONGO_INITDB_ROOT_USERNAME"] == "root"
    wait_usable(gitberth, page)

    # ---- A MongoDB database in DATABASE_URL, its URL under MongoDB's names too.
    before = gitberth.db.last_deployment_id(app.id)
    said = add_database(gitberth, page, app, kind="MongoDB")
    assert said.startswith("Added the database "), said
    gitberth.wait_deploy(app.id, after=before, timeout=300)
    rows = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ? ORDER BY Id", app.id)
    assert [(r["Kind"], r["Server"], r["Variable"]) for r in rows] == [("MongoDb", MONGO, "DATABASE_URL")], rows
    name = rows[0]["Name"]
    env = engine.env(app.container)
    url = urlsplit(env["DATABASE_URL"])
    assert (url.scheme, url.hostname, url.port, url.path.lstrip("/"), unquote(url.username), url.query) == ("mongodb", MONGO, 27017, name, name, f"authSource={name}"), env["DATABASE_URL"]
    assert env["MONGODB_URI"] == env["DATABASE_URL"] == env["MONGO_URL"], env
    log = gitberth.deploy_log(gitberth.db.last_deployment_id(app.id))
    assert unquote(url.password) not in log, "the MongoDB password is in the deploy log"

    # ---- The app's own code writes and reads a document; its user reads its own database alone and writes no other.
    got = check(mongo_app.lan, add="from production")
    assert got["docs"] == ["from production"] and got["database"] == name, got
    assert got["databases"] == [name] and got["other"] == "refused", got
    assert all(got["names"].values()), got
    users = json.loads(admin_js(engine, MONGO, f"print(JSON.stringify(c.getDB('{name}').getUsers().users.map(u => u.roles)))"))
    assert users == [[{"role": "readWrite", "db": name}]], users

    # ---- Previews with a copy of production's: the preview's own database holds production's document.
    gitberth.open(page, f"/apps/{app.key}/settings")
    section = page.locator("#sec-previews")
    section.wait_for()
    section.get_by_role("radio", name="Pull requests", exact=True).click()
    section.get_by_role("radio", name="A copy of production's").click()
    section.get_by_role("button", name="Save previews").click()
    gitberth.snackbar(page, "Saved")
    number, sha = open_pull(mongo_app.repo, "mongo-preview", "A preview with a copy")
    preview = gitberth.wait_preview(app.id, pr=number, timeout=180)
    wait_deployed(gitberth, preview["Id"], sha, timeout=480)
    own = next(r for r in gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", preview["Id"]) if r["Kind"] == "MongoDb")
    assert own["Name"] != name and own["Server"] == MONGO, own
    plog = gitberth.deploy_log(gitberth.db.last_deployment_id(preview["Id"]))
    assert f"a copy of production's {name}" in plog and f"Copied production's data into {own['Name']}" in plog, plog[-3000:]
    preview_lan = gitberth.lan_url(preview["Id"])
    got = check(preview_lan, add="from the preview")
    assert got["docs"] == ["from production", "from the preview"] and got["databases"] == [own["Name"]], got
    assert check(mongo_app.lan)["docs"] == ["from production"], "the preview's copy changed production"

    # ---- Saved, deleted with its data, picked back: its database and document come back as its own user's.
    mongo_row = gitberth.db.one("SELECT * FROM Apps WHERE Container = ? OR Slug = ?", MONGO, MONGO)
    path = save_backup(gitberth, page, str(tmp_path), {f"app:{app.id}", "gitberth", f"database:{MONGO}", f"app:{mongo_row['Id']}"})
    delete_with_data(gitberth, page, app)
    gitberth.wait_app(app.slug, gone=True)
    until(lambda: admin_js(engine, MONGO, f"print(c.getDB('{name}').getUsers().users.length)") == "0", 60, "the app's MongoDB user to be dropped")
    assert name not in admin_js(engine, MONGO, "print(c.getDB('admin').runCommand({listDatabases: 1, nameOnly: true}).databases.map(d => d.name).join(' '))").split()
    restore_picked(gitberth, page, path, f"app:{app.id}")
    row = gitberth.wait_app(app.slug, timeout=60)
    lan = gitberth.lan_url(row["Id"])
    until(lambda: (a := answer(f"{lan}/check")) and a.get("docs") == ["from production"], 300, "the restored app to read its document", interval=3,
          seen=lambda: answer(f"{lan}/check"))

    # ---- Import data › Upload a dump: a gzipped archive of another database, replacing what's there.
    admin_js(engine, MONGO, "c.getDB('seed_src').gbe2e_docs.insertMany([{note: 'from the archive'}, {note: 'second'}]); print('ok')")
    env = engine.env(MONGO)
    engine.exec(MONGO, "sh", "-c", "mongodump --quiet --host 127.0.0.1 --username \"$U\" --password \"$P\" --authenticationDatabase admin "
                "--db seed_src --archive=/tmp/seed.agz --gzip", env={"U": env["MONGO_INITDB_ROOT_USERNAME"], "P": env["MONGO_INITDB_ROOT_PASSWORD"]})
    archive = tmp_path / "seed.agz"
    docker("cp", f"{MONGO}:/tmp/seed.agz", str(archive))
    engine.exec(MONGO, "rm", "-f", "/tmp/seed.agz")
    admin_js(engine, MONGO, "c.getDB('seed_src').dropDatabase(); print('ok')")
    restored = next(r for r in gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", row["Id"]) if r["Kind"] == "MongoDb")
    section = open_section(gitberth, page, SimpleNamespace(key=row["Container"] or f"gb-{row['Slug']}"))
    section.get_by_role("button", name=f"Import data into {restored['Name']}").click()
    dialog = page.locator("#gb-import-dialog")
    dialog.wait_for()
    dialog.get_by_role("radio", name=re.compile("^Upload a dump")).click()
    page.locator("#gb-import-file").set_input_files(str(archive))
    until(lambda: page.locator("#gb-import-uploaded").count() > 0, 60, "the archive to upload", seen=lambda: flat(dialog.inner_text()))
    replace = page.locator(".mud-dialog").get_by_role("switch", name="Replace what's there")
    until(lambda: replace.count() > 0, 30, "Replace what's there to be offered", seen=lambda: flat(page.locator(".mud-dialog").inner_text()))
    if replace.get_attribute("aria-checked") != "true":
        replace.click()
    page.locator(".mud-dialog").get_by_role("button", name=re.compile(r"import$", re.IGNORECASE)).click()
    banner = page.locator(".mud-dialog .gb-banner")
    until(lambda: banner.count() > 0, 180, "the import to end", seen=lambda: flat(page.locator(".mud-dialog").inner_text()))
    text = flat(page.locator(".mud-dialog").inner_text())
    assert "Replaced what" in text and "(its database seed_src)" in text, text
    page.locator(".mud-dialog").get_by_role("button", name="Close").click()
    got = check(lan)
    assert got["docs"] == ["from the archive", "second"] and got["databases"] == [restored["Name"]], got
    assert "seed_src" not in admin_js(engine, MONGO, "print(c.getDB('admin').runCommand({listDatabases: 1, nameOnly: true}).databases.map(d => d.name).join(' '))").split()
    kept = engine.exec(config.GITBERTH_CONTAINER, "sh", "-c", f"ls /data/dumps/{MONGO}/").split()
    assert any(k.startswith(restored["Name"]) and k.endswith(".archive.gz") for k in kept), kept
    remove_uploaded(gitberth, page)


# ---- Move in: a MongoDB copied from the old host ----

PROVIDER = "gbe2e-mongo-provider"


def test_move_in_copies_a_mongodb_and_the_app_comes_up_reading_it(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    from test_59_move_in import give_token, made_app, move, open_host, pick_database, review

    gitberth.open(page, "/settings#features")
    switch = page.locator("#features").get_by_role("switch", name="Vercel", exact=True)
    if switch.get_attribute("aria-checked") != "true":
        switch.click()
        until(lambda: switch.get_attribute("aria-checked") == "true", 15, "Vercel's switch on")
    password = f"Pr0v:{secrets.token_hex(4)}@x"
    project = uniq("mgshop")
    token = uniq("vercel-e2e-token")
    docker("rm", "-fv", PROVIDER, check=False)
    try:
        docker("run", "-d", "--name", PROVIDER, "--network", "gitberth", "--label", "gbe2e.part=provider",
               "-e", "MONGO_INITDB_ROOT_USERNAME=admin", "-e", f"MONGO_INITDB_ROOT_PASSWORD={password}x", "mongo:8.0", timeout=600)

        def provider_js(script, user="admin", pw=password + "x", db="admin"):
            body = (f"const c = new Mongo('mongodb://' + os.hostname() + ':27017/?directConnection=true&serverSelectionTimeoutMS=3000'); "
                    f"c.getDB('{db}').auth(process.env.U, process.env.P); " + script)
            return engine.exec(PROVIDER, "mongosh", "--quiet", "--nodb", "--eval", body, env={"U": user, "P": pw}, check=False).strip()

        until(lambda: provider_js("print('up')") == "up", 180, "the provider's MongoDB to take connections", seen=lambda: engine.logs(PROVIDER, tail=5))
        provider_js("c.getDB('shop_prod').createUser({user: 'shop_owner', pwd: process.env.PW, roles: [{role: 'readWrite', db: 'shop_prod'}]}); print('ok')".replace(
            "process.env.PW", json.dumps(password)))
        provider_js("c.getDB('shop_prod').gbe2e_docs.insertMany([{note: 'from the old host'}, {note: 'second'}]); print('ok')", user="shop_owner", pw=password, db="shop_prod")
        url = f"mongodb://shop_owner:{quote(password, safe='')}@{PROVIDER}:27017/shop_prod?authSource=shop_prod&retryWrites=true&w=majority&tls=false"
        files = {name: open(os.path.join(APP_DIR, name), encoding="utf-8").read() for name in ("package.json", "server.mjs")}
        repo = github.create_repo(project, template="", files=files)
        project_id = f"prj_{secrets.token_hex(6)}"
        hosts.load("vercel", {
            "tokens": [token], "user": {"id": "user_e2e", "username": "e2e", "name": "E2E"}, "teams": [],
            "projects": [{
                "id": project_id, "name": project, "accountId": "user_e2e", "framework": None, "nodeVersion": "22.x", "rootDirectory": None,
                "installCommand": None, "buildCommand": None, "outputDirectory": None,
                "link": {"type": "github", "org": repo.owner, "repo": repo.name, "repoId": 4646, "productionBranch": "main", "deployHooks": []},
            }],
            "env": {project_id: [{"key": "DATABASE_URL", "value": url, "target": ["production", "preview"]}]},
            "domains": {project_id: []},
        })
        open_host(gitberth, page, "Vercel")
        give_token(page, token)
        section = review(page, project)
        store = section.locator(".gb-mv-store[aria-label='shop_prod']")
        store.wait_for()
        assert flat(store.locator(".gb-mv-hint").inner_text()).startswith("Suggested: Copy it here."), flat(store.inner_text())
        options = pick_database(section, "shop_prod", "Copy it here", where=MONGO)
        assert any(o.startswith(f"{MONGO} · MongoDB") for o in options) and "A new MongoDB server" in options, options
        title, steps, todo = move(page)
        assert title == "Moved in", (title, steps, todo)
        texts = [t for _, t in steps]
        assert any(t.startswith("Copy the data of shop_prod") for t in texts), texts
        assert all(state == "done" for state, _ in steps), steps
        app = apps.track(made_app(gitberth, project))
        databases = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", app.id)
        assert [(d["Kind"], d["Server"], d["Variable"], d["Name"]) for d in databases] == [("MongoDb", MONGO, "DATABASE_URL", "shop_prod")], databases
        gitberth.wait_deploy(app.id, timeout=900)
        env = engine.env(app.container)
        moved = urlsplit(env["DATABASE_URL"])
        # The database's own variable is Gitberth's URL of it at every deploy (its old options, TLS among them, gone).
        assert (moved.scheme, moved.hostname, moved.path, moved.query) == ("mongodb", MONGO, "/shop_prod", "authSource=shop_prod"), env["DATABASE_URL"]
        lan = gitberth.lan_url(app.id)
        got = until(lambda: (a := answer(f"{lan}/check")) and a.get("docs") and a, 180, "the moved app to read its documents", interval=3, seen=lambda: answer(f"{lan}/check"))
        assert got["docs"] == ["from the old host", "second"] and got["databases"] == ["shop_prod"], got
        assert password not in gitberth.logs(since=int(scenario.t0) - 2), "the provider's password is in Gitberth's log"
    finally:
        docker("rm", "-fv", PROVIDER, check=False)
