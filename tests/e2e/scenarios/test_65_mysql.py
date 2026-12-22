"""Scenario 65: MySQL and MariaDB add-ons, as complete as Postgres's (B1).

The mysql app (tests/e2e/apps/mysql): mysql2 reading and writing the database Gitberth gives it. GET /check?db=VAR&add=x
makes its table when it isn't there, adds a row, and answers its rows, the server's version, the databases its user sees
and which of MySQL's parts (MYSQL_HOST…) it was given.

- Settings › Databases sets up a MySQL server and a MariaDB server (mysql:8.4 and mariadb:11.4, pinned by digest), each
  an app on Gitberth's network with nothing published, its root password a secret variable.
- The app gets a MySQL database in DATABASE_URL and a MariaDB one in MARIADB_URL: a database and a user of its own on
  each, which sees only its database; DATABASE_URL is mysql://, and MYSQL_URL, MYSQL_HOST… come with the first. Its
  code writes and reads a row in each.
- Previews with a copy of production's: a pull request's preview gets its own MySQL database holding production's row.
- Saved (the app and the MySQL server), the app deleted with its data (its database and user dropped), the app picked
  back from the backup: its database comes back with its row, loaded as its own user, and the app reads it.
- Each server itself picked from the same backup, as a copy beside it: every database it held comes back on the copy
  (the app's with its row, loaded as the app's user), and the app's user signs in there with its saved password.
- Import data › Upload a dump into its MariaDB database (Replace what's there): a mysqldump file with a DEFINER on its
  view and a GTID statement only root may run; it's loaded as the app's user, the DEFINER taken out, the GTID statement
  left out and said, and what the database held kept in a file first.
- Move in from Vercel's stand-in: a project whose DATABASE_URL is a MySQL "provider" on Gitberth's network, Copy it here
  onto the MySQL server: the rows copied, and the app comes up reading them.

Left to the unit tests (MySqlTests): the SQL and its quoting, names and passwords, the variables, the dump filter's
cases, the backup's commands and the rights they run with, import refusals, and Move in's choices and rewrites.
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

MYSQL, MARIADB = "mysql", "mariadb"
SERVER_SAID = r"(MySQL|MariaDB) server|couldn't|failed|Nothing was created|refused"
APP_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "apps", "mysql")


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
    got = until(lambda: (a := answer(url)) and "error" not in a and a, 90, f"the app's /check for {db}", interval=2, seen=lambda: answer(url))
    return got


def root_sql(engine, server, sql, database=None, client=None):
    """SQL as the server's root (its password from its own settings), its rows as lines."""
    env = engine.env(server)
    password = env.get("MYSQL_ROOT_PASSWORD") or env.get("MARIADB_ROOT_PASSWORD") or ""
    client = client or ("mariadb" if server == MARIADB else "mysql")
    args = [client, "-uroot", "-N", "-B", "-e", sql] + ([database] if database else [])
    return [line for line in engine.exec(server, *args, env={"MYSQL_PWD": password}).splitlines() if line]


def granted(grants, database):
    """Whether SHOW GRANTS names the app's database escaped, as _ and % are wildcards in a grant (the security review of
    2026-12-21). The client's batch mode prints each backslash twice: it's read back as one."""
    escaped = "ON `" + database.replace("\\", "\\\\").replace("_", "\\_").replace("%", "\\%") + "`.*"
    return any(escaped in g.replace("\\\\", "\\") for g in grants)


def create_server(gitberth, page, engine, kind):
    """Settings › Databases › Create a MySQL (or MariaDB) server, unless the rig has one already."""
    name = MYSQL if kind == "MySQL" else MARIADB
    if engine.exists(name):
        return
    gitberth.open(page, "/settings")
    section = page.locator("#databases")
    section.wait_for()
    until(lambda: section.locator(".gb-skel").count() == 0, 30, "Settings › Databases to load", seen=section.inner_text)
    section.get_by_role("button", name=f"Create a {kind} server").click()
    said = flat(gitberth.snackbar(page, SERVER_SAID, timeout=600_000))
    assert said == f"The {kind} server {name} is ready: new {kind} databases go on it.", said


def wait_usable(gitberth, page, name):
    def said():
        gitberth.open(page, "/settings")
        section = page.locator("#databases")
        section.wait_for()
        until(lambda: section.locator(".gb-skel").count() == 0, 30, "Settings › Databases to load", seen=section.inner_text)
        rows = section.locator("[aria-label='MySQL and MariaDB servers'] [role=listitem]", has_text=name)
        return flat(rows.first.inner_text()) if rows.count() else ""
    until(lambda: "Gitberth uses it" in said(), 120, f"Gitberth to use {name}", interval=3, seen=said)


def remove_copy(gitberth, page, engine, container):
    """A server's copy removed from its page, with its volume (its container's name typed in)."""
    gitberth.open(page, f"/apps/{container}/settings")
    page.locator("#sec-remove").get_by_role("button", name=re.compile("^Remove")).click()
    dialog = page.locator(".mud-dialog")
    dialog.wait_for()
    dialog.get_by_role("checkbox", name=re.compile("Also delete its volumes")).click()
    dialog.locator("#gb-remove-name").fill(container)
    dialog.get_by_role("button", name=re.compile("^Remove")).click()
    engine.wait_gone(container, timeout=120)


@pytest.fixture(scope="module")
def mysql_app(gitberth, github, standins):
    with own_apps(gitberth, standins, "mysql") as (page, made):
        repo = github.create_repo(unique("my"), template="mysql")
        app = made.track(gitberth.create_git_app(page, repo.url))
        gitberth.wait_deploy(app.id, timeout=480)
        lan = gitberth.lan_url(app.id)
        until(lambda: answer(lan + "/") == {"ok": True}, 90, "the mysql app to answer", interval=1)
        yield SimpleNamespace(page=page, app=app, lan=lan, repo=repo)


def test_an_app_gets_mysql_and_mariadb_databases_previews_copies_a_backup_brings_one_back_and_a_dump_goes_in(mysql_app, gitberth, engine, tmp_path):
    from test_40_save_restore import delete_with_data, remove_uploaded, restore_picked, save_backup

    app, page = mysql_app.app, mysql_app.page

    # ---- The servers: set up from Settings › Databases, pinned by digest, nothing published.
    create_server(gitberth, page, engine, "MySQL")
    create_server(gitberth, page, engine, "MariaDB")
    for name, image in ((MYSQL, "mysql:8.4@sha256:"), (MARIADB, "mariadb:11.4@sha256:")):
        server = engine.wait_running(name, timeout=120)
        assert server["Config"]["Image"].startswith(image), server["Config"]["Image"]
        assert not server["HostConfig"].get("PortBindings"), server["HostConfig"].get("PortBindings")
        assert name in (server["NetworkSettings"]["Networks"]["gitberth"]["Aliases"] or []), server["NetworkSettings"]["Networks"]["gitberth"]
        wait_usable(gitberth, page, name)

    # ---- A MySQL database in DATABASE_URL, a MariaDB one in MARIADB_URL.
    before = gitberth.db.last_deployment_id(app.id)
    said = add_database(gitberth, page, app, kind="MySQL")
    assert said.startswith("Added the database "), said
    gitberth.wait_deploy(app.id, after=before, timeout=300)
    before = gitberth.db.last_deployment_id(app.id)
    said = add_database(gitberth, page, app, kind="MariaDB", variable="MARIADB_URL")
    assert said.startswith("Added the database "), said
    gitberth.wait_deploy(app.id, after=before, timeout=300)

    rows = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ? ORDER BY Id", app.id)
    assert [(r["Kind"], r["Server"], r["Variable"]) for r in rows] == [("MySql", MYSQL, "DATABASE_URL"), ("MariaDb", MARIADB, "MARIADB_URL")], rows
    my_db, maria_db = rows[0]["Name"], rows[1]["Name"]
    env = engine.env(app.container)
    url = urlsplit(env["DATABASE_URL"])
    assert (url.scheme, url.hostname, url.port, url.path.lstrip("/"), unquote(url.username)) == ("mysql", MYSQL, 3306, my_db, my_db), env["DATABASE_URL"]
    assert env["MYSQL_URL"] == env["DATABASE_URL"] and env["MYSQL_HOST"] == MYSQL and env["MYSQL_PORT"] == "3306", env
    assert (env["MYSQL_USER"], env["MYSQL_DATABASE"], env["MYSQL_PASSWORD"]) == (my_db, my_db, unquote(url.password)), env
    assert urlsplit(env["MARIADB_URL"]).hostname == MARIADB
    log = gitberth.deploy_log(gitberth.db.last_deployment_id(app.id))
    assert unquote(url.password) not in log, "the MySQL password is in the deploy log"

    # ---- The app's own code writes and reads a row in each; its users see only their own databases.
    got = check(mysql_app.lan, add="from production")
    assert got["rows"] == ["from production"] and "8.4" in got["version"], got
    assert got["databases"] == sorted(["information_schema", "performance_schema", my_db]), got["databases"]
    assert all(got["parts"].values()) and got["partsMatch"], got
    got = check(mysql_app.lan, db="MARIADB_URL", add="maria row")
    assert got["rows"] == ["maria row"] and "MariaDB" in got["version"], got
    # Named after the app too, on its own server: its user sees that one database alone.
    assert got["databases"] == sorted(["information_schema", maria_db]), got["databases"]
    grants = root_sql(engine, MYSQL, f"SHOW GRANTS FOR '{my_db}'@'%'")
    assert granted(grants, my_db) and not any("ON *.*" in g and "USAGE" not in g for g in grants), grants
    # Its grant names its database alone: a database whose name only fits it as a pattern (_ is any one character in a
    # grant) isn't its user's.
    assert "_" in my_db, my_db
    lookalike = my_db.replace("_", "x", 1)
    root_sql(engine, MYSQL, f"CREATE DATABASE `{lookalike}`")
    try:
        got = check(mysql_app.lan)
        assert lookalike not in got["databases"] and my_db in got["databases"], got["databases"]
    finally:
        root_sql(engine, MYSQL, f"DROP DATABASE `{lookalike}`")

    # ---- Previews with a copy of production's: the preview's own database holds production's row.
    gitberth.open(page, f"/apps/{app.key}/settings")
    section = page.locator("#sec-previews")
    section.wait_for()
    section.get_by_role("radio", name="Pull requests", exact=True).click()
    section.get_by_role("radio", name="A copy of production's").click()
    section.get_by_role("button", name="Save previews").click()
    gitberth.snackbar(page, "Saved")
    number, sha = open_pull(mysql_app.repo, "mysql-preview", "A preview with a copy")
    preview = gitberth.wait_preview(app.id, pr=number, timeout=180)
    wait_deployed(gitberth, preview["Id"], sha, timeout=480)
    preview_rows = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ? ORDER BY Id", preview["Id"])
    preview_my = next(r for r in preview_rows if r["Kind"] == "MySql")
    assert preview_my["Name"] != my_db and preview_my["Server"] == MYSQL, preview_rows
    plog = gitberth.deploy_log(gitberth.db.last_deployment_id(preview["Id"]))
    assert f"a copy of production's {my_db}" in plog and f"Copied production's data into {preview_my['Name']}" in plog, plog[-3000:]
    preview_lan = gitberth.lan_url(preview["Id"])
    assert check(preview_lan)["rows"] == ["from production"]
    assert root_sql(engine, MYSQL, "SELECT note FROM gbe2e_rows", database=my_db) == ["from production"], "the preview's copy changed production"

    # ---- Saved, deleted with its data, picked back: its database and row come back as its own user's.
    # Both servers with it: a picked app's databases come back only from its servers' dumps.
    servers = [gitberth.db.one("SELECT * FROM Apps WHERE Container = ? OR Slug = ?", name, name) for name in (MYSQL, MARIADB)]
    path = save_backup(gitberth, page, str(tmp_path), {f"app:{app.id}", "gitberth", f"database:{MYSQL}", f"database:{MARIADB}"}
                       | {f"app:{s['Id']}" for s in servers})
    delete_with_data(gitberth, page, app)
    gitberth.wait_app(app.slug, gone=True)
    until(lambda: my_db not in root_sql(engine, MYSQL, "SHOW DATABASES"), 60, "the app's MySQL database to be dropped")
    assert root_sql(engine, MYSQL, f"SELECT COUNT(*) FROM mysql.user WHERE User = '{my_db}'") == ["0"], "its user stayed"
    restore_picked(gitberth, page, path, f"app:{app.id}")
    row = gitberth.wait_app(app.slug, timeout=60)
    lan = gitberth.lan_url(row["Id"])
    until(lambda: (a := answer(f"{lan}/check")) and a.get("rows") == ["from production"], 300, "the restored app to read its row", interval=3,
          seen=lambda: answer(f"{lan}/check"))
    assert root_sql(engine, MYSQL, "SELECT note FROM gbe2e_rows", database=my_db) == ["from production"]

    # ---- Each server itself picked from the same backup, as a copy beside it: every database it held comes back on the
    # copy, loaded as its own user, whose saved password works there (the accounts went in again after the loads).
    for server, database, note, password, client in ((servers[0], my_db, "from production", unquote(url.password), "mysql"),
                                                     (servers[1], maria_db, "maria row", unquote(urlsplit(env["MARIADB_URL"]).password), "mariadb")):
        copy_name = restore_picked(gitberth, page, path, f"app:{server['Id']}", copy=True)
        copy_row = until(lambda: gitberth.db.one("SELECT * FROM Apps WHERE Name = ?", copy_name), 60, f"{copy_name} in Gitberth's database")
        copy_server = copy_row["Container"] or f"gb-{copy_row['Slug']}"
        assert copy_server not in (MYSQL, MARIADB), copy_row
        engine.wait_running(copy_server, timeout=120)
        assert root_sql(engine, copy_server, "SELECT note FROM gbe2e_rows", database=database, client=client) == [note], copy_server
        signed_in = engine.exec(copy_server, client, f"-u{database}", "-N", "-B", "-e", "SELECT note FROM gbe2e_rows", database,
                                env={"MYSQL_PWD": password})
        assert signed_in.splitlines() == [note], signed_in
        grants = root_sql(engine, copy_server, f"SHOW GRANTS FOR '{database}'@'%'", client=client)
        assert granted(grants, database) and not any("ON *.*" in g and "USAGE" not in g for g in grants), grants
        remove_copy(gitberth, page, engine, copy_server)
        gitberth.wait_app(copy_row["Slug"], gone=True)

    # ---- Import data › Upload a dump into its MariaDB database, replacing what's there.
    restored_maria = next(r for r in gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", row["Id"]) if r["Kind"] == "MariaDb")
    dump = tmp_path / "shop.sql"
    dump.write_text(
        "-- MySQL dump 10.13  Distrib 8.4.0\n"
        "/*!40101 SET NAMES utf8mb4 */;\n"
        "SET @@GLOBAL.GTID_PURGED=/*!80000 '+'*/ '3E11FA47-71CA-11E1-9E33-C80AA9429562:1-5';\n"
        "DROP TABLE IF EXISTS `gbe2e_rows`;\n"
        "CREATE TABLE `gbe2e_rows` (`id` int NOT NULL AUTO_INCREMENT, `note` varchar(100) NOT NULL, PRIMARY KEY (`id`));\n"
        "INSERT INTO `gbe2e_rows` VALUES (1,'from the dump'),(2,'DEFINER=`root`@`%` stays in the data');\n"
        "/*!50001 CREATE ALGORITHM=UNDEFINED */\n"
        "/*!50013 DEFINER=`someone_else`@`%` SQL SECURITY DEFINER */\n"
        "/*!50001 VIEW `gbe2e_count` AS select count(0) AS `n` from `gbe2e_rows` */;\n", encoding="utf-8")
    section = open_section(gitberth, page, SimpleNamespace(key=row["Container"] or f"gb-{row['Slug']}"))
    # Both databases are named after the app: the MariaDB one is the row on mariadb.
    section.get_by_role("listitem").filter(has_text=f"on {MARIADB}").get_by_role("button", name=f"Import data into {restored_maria['Name']}").click()
    dialog = page.locator("#gb-import-dialog")
    dialog.wait_for()
    dialog.get_by_role("radio", name=re.compile("^Upload a dump")).click()
    page.locator("#gb-import-file").set_input_files(str(dump))
    until(lambda: page.locator("#gb-import-uploaded").count() > 0, 60, "the dump to upload", seen=lambda: flat(dialog.inner_text()))
    replace = page.locator(".mud-dialog").get_by_role("switch", name="Replace what's there")
    until(lambda: replace.count() > 0, 30, "Replace what's there to be offered", seen=lambda: flat(page.locator(".mud-dialog").inner_text()))
    if replace.get_attribute("aria-checked") != "true":
        replace.click()
    page.locator(".mud-dialog").get_by_role("button", name=re.compile(r"import$", re.IGNORECASE)).click()
    banner = page.locator(".mud-dialog .gb-banner")
    until(lambda: banner.count() > 0, 180, "the import to end", seen=lambda: flat(page.locator(".mud-dialog").inner_text()))
    text = flat(page.locator(".mud-dialog").inner_text())
    assert "Replaced what" in text and "DEFINER clause was taken out" in text and "only root may run" in text, text
    page.locator(".mud-dialog").get_by_role("button", name="Close").click()
    got = check(lan, db="MARIADB_URL")
    assert got["rows"] == ["from the dump", "DEFINER=`root`@`%` stays in the data"] and got["view"] == 2, got
    definer = root_sql(engine, MARIADB, f"SELECT DEFINER FROM information_schema.VIEWS WHERE TABLE_SCHEMA = '{restored_maria['Name']}'")
    assert definer == [f"{restored_maria['Role']}@%"], definer
    kept = engine.exec(config.GITBERTH_CONTAINER, "sh", "-c", f"ls /data/dumps/{MARIADB}/").split()
    assert any(k.startswith(restored_maria["Name"]) and k.endswith(".sql") for k in kept), kept
    remove_uploaded(gitberth, page)


# ---- Move in: a MySQL database copied from the old host ----

PROVIDER = "gbe2e-mysql-provider"


def test_move_in_copies_a_mysql_database_and_the_app_comes_up_reading_it(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    from test_59_move_in import give_token, made_app, move, move_in_hosts_on, open_host, pick_database, review  # noqa: F401

    gitberth.open(page, "/settings#features")
    switch = page.locator("#features").get_by_role("switch", name="Vercel", exact=True)
    if switch.get_attribute("aria-checked") != "true":
        switch.click()
        until(lambda: switch.get_attribute("aria-checked") == "true", 15, "Vercel's switch on")
    password = f"Pr0v:{secrets.token_hex(4)}@x"
    project = uniq("myshop")
    token = uniq("vercel-e2e-token")
    docker("rm", "-fv", PROVIDER, check=False)
    try:
        docker("run", "-d", "--name", PROVIDER, "--network", "gitberth", "--label", "gbe2e.part=provider",
               "-e", f"MYSQL_ROOT_PASSWORD={password}x", "-e", "MYSQL_DATABASE=shop_prod", "-e", "MYSQL_USER=shop_owner", "-e", f"MYSQL_PASSWORD={password}",
               "mysql:8.4", timeout=600)
        until(lambda: "mysqld is alive" in engine.exec(PROVIDER, "mysqladmin", "ping", "-h", "127.0.0.1", "--protocol=tcp", "-ushop_owner",
                                                        env={"MYSQL_PWD": password}, check=False),
              180, "the provider's MySQL to take connections", seen=lambda: engine.logs(PROVIDER, tail=5))
        engine.exec(PROVIDER, "mysql", "-ushop_owner", "shop_prod", "-e",
                    "CREATE TABLE gbe2e_rows (id INT AUTO_INCREMENT PRIMARY KEY, note VARCHAR(100) NOT NULL); "
                    "INSERT INTO gbe2e_rows (note) VALUES ('from the old host'), ('second');", env={"MYSQL_PWD": password})
        url = f"mysql://shop_owner:{quote(password, safe='')}@{PROVIDER}:3306/shop_prod?ssl-mode=REQUIRED"
        files = {name: open(os.path.join(APP_DIR, name), encoding="utf-8").read() for name in ("package.json", "server.mjs")}
        repo = github.create_repo(project, template="", files=files)
        project_id = f"prj_{secrets.token_hex(6)}"
        hosts.load("vercel", {
            "tokens": [token], "user": {"id": "user_e2e", "username": "e2e", "name": "E2E"}, "teams": [],
            "projects": [{
                "id": project_id, "name": project, "accountId": "user_e2e", "framework": None, "nodeVersion": "22.x", "rootDirectory": None,
                "installCommand": None, "buildCommand": None, "outputDirectory": None,
                "link": {"type": "github", "org": repo.owner, "repo": repo.name, "repoId": 4343, "productionBranch": "main", "deployHooks": []},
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
        options = pick_database(section, "shop_prod", "Copy it here", where=MYSQL)
        assert any(o.startswith(f"{MYSQL} · MySQL") for o in options) and "A new MySQL server" in options, options
        title, steps, todo = move(page)
        assert title == "Moved in", (title, steps, todo)
        texts = [t for _, t in steps]
        assert any(t.startswith("Copy the data of shop_prod") for t in texts), texts
        assert all(state == "done" for state, _ in steps), steps
        app = apps.track(made_app(gitberth, project))
        databases = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", app.id)
        assert [(d["Kind"], d["Server"], d["Variable"]) for d in databases] == [("MySql", MYSQL, "DATABASE_URL")], databases
        gitberth.wait_deploy(app.id, timeout=900)
        env = engine.env(app.container)
        moved = urlsplit(env["DATABASE_URL"])
        assert (moved.scheme, moved.hostname, moved.query) == ("mysql", MYSQL, ""), env["DATABASE_URL"]
        lan = gitberth.lan_url(app.id)
        got = until(lambda: (a := answer(f"{lan}/check")) and a.get("rows") and a, 180, "the moved app to read its rows", interval=3, seen=lambda: answer(f"{lan}/check"))
        assert got["rows"] == ["from the old host", "second"], got
        assert password not in gitberth.logs(since=int(scenario.t0) - 2), "the provider's password is in Gitberth's log"
    finally:
        docker("rm", "-fv", PROVIDER, check=False)
