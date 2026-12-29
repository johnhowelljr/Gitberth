"""Scenario 77: what's wrong with an app, how to fix it, and Gitberth fixing it (the panel "What's wrong and how to fix it").

An app from a repo whose program runs as a user of its own (app, 1654), and makes the folder it keeps its uploads in,
/data/uploads, as it starts.
- Its first deploy fails: nothing is at /data, and `app` may not make it. The deploy's page says so, with the log's own line,
  how to fix it and Fix it; the app's Overview says the same. Fix it adds the volume data at /data and deploys the app once:
  the new volume is given to `app`, the app starts and keeps its files there, and the Overview has no panel any more. The
  failed deploy's page still says what was wrong, without a button.
- A push that needs MAILER_KEY is rolled back. The panel asks for it: Save and deploy waits for a value, saves it as a
  secret, and the new version starts with it.
- The running version keeps its database in a folder of its own container. The Overview's advice says a deploy throws it
  away; its fix adds a volume there. With a release command that fails, that deploy is rolled back: the old version has its
  database still, and the volume isn't left with a copy. With one that works, the database is copied into the volume as the
  old version stops, before the release command, which reads it there; it's still `app`'s.
A Node app without a Dockerfile, whose lock file lacks a workspace it uses: npm ci refuses to install. Fix it sets its
install command, and the next build installs with that. Its build script then stops without SITE_NAME: the panel asks for it,
and Save and deploy passes it to the build, whose page has it.
A container made by hand that stopped at the same folder: Fix it on its Overview makes it again with a new volume that its
user can write in, and starts it.

Left to the unit tests (tests/Gitberth.Tests/Diagnosis): every other thing the panel recognizes, and its fixes.
"""
import json
import re

from e2e.engine import docker
from e2e.net import call
from e2e.wait import until
from test_02_pull_request_previews import wait_finished
from test_19_declared_volumes import check_succeeded, log_texts, read_file, volume_mounts, volume_rows, wait_final, write_file
from test_42_commands import set_release

USER = 1654

DOCKERFILE = f"""FROM python:3.12-alpine
RUN adduser -D -u {USER} app && mkdir /var/lib/notes && chown app /var/lib/notes
WORKDIR /app
COPY . .
ENV UPLOADS_DIR=/data/uploads
USER app
EXPOSE 8080
CMD ["python3", "-u", "/app/start.py"]
"""

START = """import os
import runpy

os.makedirs(os.environ["UPLOADS_DIR"], exist_ok=True)
runpy.run_path("/app/server.py", run_name="__main__")
"""

NEEDS_KEY = """import os
import sys

if not os.environ.get("MAILER_KEY"):
    sys.exit("Missing required environment variable: MAILER_KEY")
""" + START

NOTES = "/var/lib/notes/notes.db"


def panel(page):
    """The panel, once it's there."""
    found = page.locator("section.gb-findings")
    found.wait_for(timeout=30_000)
    return found


def finding(page, id):
    row = panel(page).locator(f"li.gb-finding[data-finding='{id}']")
    row.wait_for(timeout=30_000)
    return row


def words(row, part):
    return " ".join(row.locator(f".gb-finding-{part}").inner_text().split())


def no_panel(page, gitberth, app_key):
    """The app's Overview without the panel, once everything on it is drawn."""
    gitberth.open(page, f"/apps/{app_key}")
    page.locator(".gb-hero-actions").wait_for()
    page.wait_for_load_state("networkidle")
    assert page.locator("section.gb-findings").count() == 0, page.locator("section.gb-findings").inner_text()


def fix(page, gitberth, row, app, button="Fix it"):
    """The finding's button: the page goes to the deploy it started, which is waited for. Returns its row."""
    # The button may be on a deploy's page already: the failed one's.
    was = page.url
    row.get_by_role("button", name=button).click()
    page.wait_for_url(lambda url: url != was and re.search(rf"/apps/{app.id}/deployments/\d+$", url) is not None, timeout=60_000)
    return wait_final(gitberth, int(gitberth.path_of(page).rsplit("/", 1)[-1]))


def owner(container, path):
    return docker("exec", container, "stat", "-c", "%u", path).strip()


def test_a_git_app_is_told_whats_wrong_and_fixed(page, gitberth, github, engine, apps, uniq):
    repo = github.create_repo(uniq("fix"), files={"Dockerfile": DOCKERFILE, "start.py": START})
    app = apps.track(gitberth.create_git_app(page, repo.url))
    data, notes = f"gb-{app.slug}-data", f"gb-{app.slug}-notes"

    # ---- A folder it can't write to, on its first deploy ----
    first = gitberth.wait_deploy(app.id, statuses=("Failed",), timeout=420)
    gitberth.open(page, f"/apps/{app.id}/deployments/{first['Id']}")
    row = finding(page, "folder:/data")
    assert panel(page).locator(".gb-card-title").inner_text().startswith("What's wrong and how to fix it")
    assert words(row, "title") == "It can't write to /data"
    assert words(row, "line") == "PermissionError: [Errno 13] Permission denied: '/data'"
    assert "has no volume at /data" in words(row, "what"), words(row, "what")
    assert words(row, "how").startswith("How to fix it Add a volume at /data (Settings › Volumes) and deploy it again."), words(row, "how")
    assert words(row, "does") == f"Gitberth adds the volume data at /data, then builds and deploys {app.name} again.", words(row, "does")
    # The app's own page says it too.
    gitberth.open(page, f"/apps/{app.key}")
    assert words(finding(page, "folder:/data"), "title") == "It can't write to /data"

    fixed = fix(page, gitberth, finding(page, "folder:/data"), app)
    check_succeeded(gitberth, fixed)
    assert fixed["Id"] == first["Id"] + 1, "the fix deployed it more than once"
    assert volume_rows(gitberth, app.id) == [("data", "/data", False)]
    assert volume_mounts(engine.inspect(app.container)) == {"/data": data}
    assert f"The volume {data}, at /data, is new: it's given to the user the app runs as, so the app can write in it." in log_texts(gitberth, fixed["Id"])
    assert owner(app.container, "/data") == str(USER)
    url = gitberth.lan_url(app.id)
    gitberth.wait_answers(url)
    write_file(url, "/data/uploads/one.txt", b"kept")
    no_panel(page, gitberth, app.key)

    # What was wrong then stays readable, and there's nothing left to press.
    gitberth.open(page, f"/apps/{app.id}/deployments/{first['Id']}")
    row = finding(page, "folder:/data")
    assert f"Deploy #{fixed['Id']} came after this one, so this is how it was then." in panel(page).inner_text()
    assert row.get_by_role("button").count() == 0

    # ---- A setting the new version needs ----
    sha = repo.commit({"start.py": NEEDS_KEY}, message="Mail")["sha"]
    stopped = wait_finished(gitberth, app.id, sha, after=fixed["Id"])
    assert stopped["Status"] == "RolledBack", stopped
    gitberth.open(page, f"/apps/{app.key}")
    row = finding(page, "settings")
    assert words(row, "line") == "Missing required environment variable: MAILER_KEY"
    button, box = row.get_by_role("button", name="Save and deploy"), row.locator("#finding-MAILER_KEY")
    assert button.is_disabled() and box.get_attribute("type") == "password"
    box.fill("k-1234567890")
    until(button.is_enabled, 15, "the fix to be offered once there's a value")
    fixed = fix(page, gitberth, row, app, "Save and deploy")
    check_succeeded(gitberth, fixed)
    assert [(v["Key"], bool(v["IsSecret"])) for v in gitberth.db.env_vars(app.id)] == [("MAILER_KEY", True)]
    assert gitberth.wait_answers(url, "/env")["MAILER_KEY"] == "k-1234567890"
    assert "k-1234567890" not in gitberth.deploy_log(fixed["Id"])
    assert read_file(url, "/data/uploads/one.txt")[1] == "kept"

    # ---- A database in its own container ----
    write_file(url, NOTES, b"three notes")
    gitberth.open(page, f"/apps/{app.key}")
    row = finding(page, "data:/var/lib/notes")
    assert panel(page).locator(".gb-card-title").inner_text().startswith("Worth a look")
    assert (words(row, "title"), words(row, "line")) == ("Its data is lost with every deploy", NOTES)
    assert "What's there now is copied into it as the new version takes over." in words(row, "does"), words(row, "does")
    assert row.get_by_role("button", name="Don't show again").count() == 1

    set_release(gitberth, page, app, f"cat {NOTES} && exit 3")
    gitberth.open(page, f"/apps/{app.key}")
    failed = fix(page, gitberth, finding(page, "data:/var/lib/notes"), app)
    assert failed["Status"] == "RolledBack" and "The release command failed (exit code 3)" in failed["Error"], failed
    assert "three notes" in gitberth.deploy_log(failed["Id"]), "the release command didn't see what the old version kept"
    gitberth.wait_answers(url)
    assert read_file(url, NOTES)[1] == "three notes", "the old version lost its database"
    assert not engine.volume_exists(notes), "a copy of the old version's files was left behind"

    set_release(gitberth, page, app, f"cat {NOTES} && echo released > /var/lib/notes/release.txt")
    done = wait_final(gitberth, gitberth.deploy(page, app))
    check_succeeded(gitberth, done)
    log = log_texts(gitberth, done["Id"])
    copied = next(i for i, line in enumerate(log) if line == "==> Copying what the old version keeps in /var/lib/notes into its new volume")
    released = next(i for i, line in enumerate(log) if line.startswith("==> Running the release command"))
    started = next(i for i, line in enumerate(log) if line == "==> Starting the new container")
    assert copied < released < started, log[-60:]
    assert volume_mounts(engine.inspect(app.container)) == {"/data": data, "/var/lib/notes": notes}
    gitberth.wait_answers(url)
    assert read_file(url, NOTES)[1] == "three notes" and read_file(url, "/var/lib/notes/release.txt")[1].strip() == "released"
    assert {owner(app.container, p) for p in ("/var/lib/notes", NOTES, "/var/lib/notes/release.txt")} == {str(USER)}
    write_file(url, NOTES, b"four notes")
    no_panel(page, gitberth, app.key)
    assert not gitberth.errors(page), f"the browser reported errors: {gitberth.errors(page)}"


BUILD_JS = """if (!process.env.SITE_NAME) {
  console.error("Error: SITE_NAME is not set");
  process.exit(1);
}
require("fs").writeFileSync("site.json", JSON.stringify({ name: process.env.SITE_NAME, says: require("greeting") }));
"""

SERVER_JS = """const site = require("fs").readFileSync("site.json");
require("http").createServer((req, res) => res.end(site)).listen(process.env.PORT || 3000);
"""


def test_a_build_gitberth_makes_is_fixed_in_its_settings(page, gitberth, github, apps, uniq):
    # The package it uses is a workspace of its own, so no registry has to answer.
    shop = {"name": "shop", "version": "1.0.0", "private": True}
    repo = github.create_repo(uniq("lock"), template="", files={
        "package.json": json.dumps({**shop, "scripts": {"build": "node build.js", "start": "node server.js"}, "workspaces": ["greeting"], "dependencies": {"greeting": "1.0.0"}}),
        "package-lock.json": json.dumps({"name": "shop", "version": "1.0.0", "lockfileVersion": 3, "requires": True, "packages": {"": {"name": "shop", "version": "1.0.0"}}}),
        "greeting/package.json": json.dumps({"name": "greeting", "version": "1.0.0", "main": "index.js"}),
        "greeting/index.js": "module.exports = 'hello';\n",
        "build.js": BUILD_JS, "server.js": SERVER_JS,
    })
    app = apps.track(gitberth.create_git_app(page, repo.url))
    first = gitberth.wait_deploy(app.id, statuses=("Failed",), timeout=420)

    gitberth.open(page, f"/apps/{app.id}/deployments/{first['Id']}")
    row = finding(page, "lockfile")
    assert words(row, "title") == "Its lock file doesn't fit its package.json", words(row, "title")
    assert "npm ci" in words(row, "line"), words(row, "line")
    installed = fix(page, gitberth, row, app)
    assert json.loads(gitberth.db.app(app.slug)["BuildSettings"]) == {"installCommand": "npm install"}
    assert "Installs with the install command in its build settings, `npm install`" in log_texts(gitberth, installed["Id"])

    # ---- It installs now, and its build needs a setting: the page is the one the fix went to ----
    assert installed["Status"] == "Failed", installed
    row = finding(page, "settings")
    assert words(row, "line") == "Error: SITE_NAME is not set", words(row, "line")
    row.locator("#finding-SITE_NAME").fill("The shop")
    fixed = fix(page, gitberth, row, app, "Save and deploy")
    check_succeeded(gitberth, fixed)
    assert [(v["Key"], bool(v["IsSecret"]), bool(v["BuildTime"])) for v in gitberth.db.env_vars(app.id)] == [("SITE_NAME", False, True)]
    assert gitberth.wait_answers(gitberth.lan_url(app.id)) == {"name": "The shop", "says": "hello"}
    assert not gitberth.errors(page), f"the browser reported errors: {gitberth.errors(page)}"


def test_a_container_made_by_hand_is_fixed_and_started(page, gitberth, engine, uniq):
    name = uniq("crashed")
    docker("run", "-d", "--name", name, "-u", str(USER), "-e", "UPLOADS_DIR=/data/uploads", "python:3.12-alpine",
           "sh", "-c", 'mkdir -p "$UPLOADS_DIR" && touch "$UPLOADS_DIR/started" && exec sleep 36000')
    try:
        until(lambda: not engine.running(name), 30, "the container to stop at its folder")
        gitberth.open(page, f"/apps/{name}")
        row = finding(page, "folder:/data")
        assert words(row, "line") == "mkdir: can't create directory '/data/': Permission denied", words(row, "line")
        assert "Its settings keep files there (UPLOADS_DIR)" in words(row, "what"), words(row, "what")
        row.get_by_role("button", name="Fix it").click()
        said = gitberth.snackbar(page, r"^Fixed: it can't write to /data", timeout=120_000)
        assert "was started again with it" in said, said
        inspect = engine.wait_running(name)
        assert volume_mounts(inspect) == {"/data": f"{name}-data"}
        assert owner(name, "/data/uploads/started") == str(USER)
        until(lambda: page.locator("section.gb-findings").count() == 0, 60, "the panel to go", seen=lambda: panel(page).inner_text())
    finally:
        docker("rm", "-fv", name, check=False)
        docker("volume", "rm", f"{name}-data", check=False)
