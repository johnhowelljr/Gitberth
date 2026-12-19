"""Scenario 59: Move in, from the hosts' stand-ins through the page (move-in-plan.md).

- Vercel, the whole way: a project on a GitHub stand-in repo (a small Node app in a folder, on its production branch,
  that counts its database's rows), with a production variable, a preview one, a Sensitive one for both and a Sensitive
  one Preview has alone, a domain on the Cloudflare stand-in's zone with its www redirect (both still pointing at Vercel
  there), and Postgres variables pointing at a "provider" Postgres on Gitberth's shared network (a few rows, a password
  with special characters). New app › Vercel's button, the token, the project, the review (the Sensitive values, which
  Vercel gives to no one, named once above the variables and filled with Paste a .env; Vercel only read, never asked to
  build or change anything; Vercel's own variables noted as Gitberth's to set), its database's choice picked as the
  owner picks it (nothing is
  picked for them, and Move in waits): Copy it here, into A new Postgres server (a fresh Gitberth has none, so it's the
  only place, picked), Move in, the job's steps (the server set up first). Then: the app with its branch, folder,
  build settings and where it came from; its variables in their scopes, the Sensitive ones among them; a Postgres of its
  own on the new server under DATABASE_URL, with the rows copied and its address (sslmode=disable) in the other Postgres
  variables; its
  domain added with the www redirect on, the DNS records at the Cloudflare stand-in as they were; its first deploy
  answering with the rows and running with the Sensitive value; the audit log's line; and the token, the provider's
  password and the Sensitive values nowhere in Gitberth's data or log.
- Vercel, an app on Neon's own driver (tests/e2e/apps/neon-driver as a server, whose build reads the database once too),
  its Postgres on the provider's under Neon's two names (its pooler's and its endpoint's, made up under .internal): the
  owner picks Copy it here into the server Gitberth has; the move copies it, makes Gitberth's Neon stand-in for that
  server, saves its CA as the app's config file and points every variable at the stand-in, pooled or direct as it was;
  the first deploy's build (Gitberth's own Dockerfile) reads the rows through the stand-in, and the app answers with them
  over HTTP and the WebSocket, and with what its build read. The provider's password is nowhere in Gitberth's data or log.
- A wrong token: the host's refusal under the token box, which is empty again, on the token step.
- One project per other host merged in, with what that host is known for (the shared parts are Vercel's):
  - Heroku: an app with a web and a worker process from one Procfile, its repo typed on the review (Heroku's API never
    says it), its release phase as the web app's release command: two apps, each running its own Procfile line, the
    release command run by the web app's first deploy.
  - Netlify, Render and A repository: see HOST CASES below.
  - Railway: a web service and an API in one project, the web one naming the API by its private name and the database
    by Postgres's parts (PGHOST…), the database copied through its public address into the server Gitberth has (picked
    under Where): the private name is the API app's name here, the parts the new database's (its pre-deploy command, the
    release command, sees them), the rows copied.
  - Render, Fly.io and A repository start their databases empty on that server, each picked the same way.
  - Fly.io: an app with two process groups on the repo's Dockerfile, its web machine running and its worker's stopped,
    its secrets read inside the running one with exec (no machine started or stopped), its repo typed (Fly never says
    it), its Managed Postgres listed with the dump step and made empty: two apps, each running its group's command with
    the secret, the release command run by the web app's first deploy, the dump left for the owner.

Left to the unit tests: each host's mapping (tests/Gitberth.Tests/MoveIn), the mover's order and failures
(MoveInServiceTests), Import data (DatabaseImportTests) and the build settings at deploy (BuildSettingsTests).
"""
import json
import os
import re
import secrets
from urllib.parse import quote, urlsplit

import pytest

from e2e import config
from e2e.audit import last_id, since
from e2e.engine import docker
from e2e.net import get, get_json
from e2e.wait import until
from test_12_commit_statuses import domains_turned_on
from test_27_databases import SERVER, create_server, psql

# Gitberth's shared network, where its Postgres server reaches the provider's by name.
SHARED = "gitberth"
PROVIDER_USER, PROVIDER_DB = "shop_owner", "shop_prod"


def flat(text):
    return " ".join((text or "").split())


# ---- the provider's Postgres: the database a host's project used, before the move ----

class Provider:
    """A Postgres the way a host's managed one is to Gitberth: on its own, reached by name from Gitberth's Postgres server
    (here on Gitberth's shared network), with a table of rows and a password full of special characters."""

    def __init__(self, engine, name, aliases=()):
        self.engine = engine
        self.name = name
        # More names it answers to on Gitberth's network, as a host's own addresses for it (Neon's pooler and endpoint).
        self.aliases = list(aliases)
        # Made up at each run: a space and URL, shell and SQL characters, so every layer has to keep it whole.
        self.password = f"Mv p@ss:w/rd#?&%'\"$;{secrets.token_hex(2)}"

    @property
    def url(self):
        return f"postgresql://{PROVIDER_USER}:{quote(self.password, safe='')}@{self.name}:5432/{PROVIDER_DB}?sslmode=disable"

    def start(self):
        docker("rm", "-fv", self.name, check=False)
        docker("run", "-d", "--name", self.name, "--network", SHARED, *[x for a in self.aliases for x in ("--network-alias", a)], "--label", "gbe2e.part=provider",
               "-e", f"POSTGRES_USER={PROVIDER_USER}", "-e", f"POSTGRES_PASSWORD={self.password}", "-e", f"POSTGRES_DB={PROVIDER_DB}",
               "postgres:18", timeout=600)
        # Over TCP: the image's first, socket-only server (its set-up) doesn't count.
        until(lambda: "accepting connections" in self.engine.exec(self.name, "pg_isready", "-h", "127.0.0.1", "-U", PROVIDER_USER, check=False),
              120, f"the provider's Postgres {self.name} to take connections",
              seen=lambda: self.engine.logs(self.name, tail=5))
        self.sql("CREATE TABLE customers (id serial PRIMARY KEY, name text NOT NULL UNIQUE);"
                 "CREATE TABLE orders (id bigserial PRIMARY KEY, customer_id int NOT NULL REFERENCES customers, total numeric(10,2));"
                 "INSERT INTO customers (name) VALUES ('Ada'), ('Grace');"
                 "INSERT INTO orders (customer_id, total) VALUES (1, 12.50), (1, 3.25), (2, 40.00);")
        return self

    def sql(self, text):
        return [line for line in self.engine.exec(self.name, "psql", "-X", "-q", "-t", "-A", "-v", "ON_ERROR_STOP=1", "-U", PROVIDER_USER,
                                                  "-d", PROVIDER_DB, "-c", text).splitlines() if line]

    def remove(self):
        docker("rm", "-fv", self.name, check=False)


# ---- the page ----

# Move in's hosts are off until Settings › Features turns them on (the owner: "they won't even be visible under add app
# unless they are turned on"): turned on before each case, as the owner would, by clicking each switch.
HOST_SWITCHES = ("Vercel", "Netlify", "Heroku", "Render", "Railway", "Fly.io", "A repository")


@pytest.fixture(autouse=True)
def move_in_hosts_on(gitberth, page):
    gitberth.open(page, "/settings#features")
    section = page.locator("#features")
    for name in HOST_SWITCHES:
        switch = section.get_by_role("switch", name=name, exact=True)
        if switch.get_attribute("aria-checked") != "true":
            switch.click()
            until(lambda: switch.get_attribute("aria-checked") == "true", 15, f"{name}'s switch on")
    yield


def open_host(gitberth, page, host):
    """New app › the host's button under Move in from another host: Move in, on that host's token box."""
    gitberth.open(page, "/apps/new")
    page.locator(".gb-mv-from").get_by_role("link", name=re.compile(rf"^{re.escape(host)}\b")).click()
    page.wait_for_url(re.compile(r"/apps/move-in\?host=[a-z]+$"))
    page.locator("#mv-token").wait_for()


def give_token(page, token):
    """Types the token and presses Continue: then either the projects, or the host's refusal under the box."""
    page.locator("#mv-token").fill(token)
    page.get_by_role("button", name="Continue").click()
    until(lambda: page.locator(".gb-mv-projects").count() > 0 or page.locator(".gb-field-error").count() > 0, 60,
          "the projects or the token's refusal", seen=lambda: flat(page.locator("main").inner_text()))


def review(page, project):
    """The projects step: the project picked (the only one is, by itself), then Review it."""
    row = page.locator(".gb-mv-projects [role=checkbox]", has_text=project)
    row.wait_for()
    if row.get_attribute("aria-checked") != "true":
        row.click()
    page.get_by_role("button", name=re.compile(r"^Review")).click()
    section = page.locator(".gb-mv-project")
    section.first.wait_for(timeout=60_000)
    return section.first


def pick_database(section, name, choice, where=None):
    """What happens to a database, picked on the review as the owner picks it (nothing is picked for them): its button
    (Copy it here, Start empty here, Leave it where it is), then for a Postgres made here where it goes, under Where: a
    server's container, or "new" for A new Postgres server. Returns Where's options as the page shows them."""
    store = section.locator(f".gb-mv-store[aria-label='{name}']")
    store.wait_for()
    button = store.get_by_role("radio", name=choice, exact=True)
    button.click()
    until(lambda: button.get_attribute("aria-checked") == "true", 10, f"{choice} to be picked for {name}", seen=lambda: flat(store.inner_text()))
    if where is None:
        return []
    select = store.locator("select")
    select.wait_for()
    options = [flat(o) for o in select.locator("option").all_inner_texts()]
    select.select_option(value="(new)" if where == "new" else where)
    return options


def job_steps(page):
    """The move's steps as its page lists them: (state, text), the state done, now, failed, skipped or todo."""
    out = []
    for item in page.locator(".gb-mv-job .gb-cstep").all():
        cls = item.get_attribute("class") or ""
        state = next((s for s in ("done", "now", "failed", "skipped", "todo") if f"gb-cstep--{s}" in cls), "?")
        out.append((state, flat(item.inner_text()).removesuffix(" Open").strip()))
    return out


def move(page):
    """Move in, then its job's page until it ends: (the end banner's title, the steps, the Left for you lines)."""
    # It waits until everything is picked and every repo read: never longer than the review takes to settle.
    until(lambda: page.get_by_role("button", name="Move in", exact=True).is_enabled(), 30, "Move in to be ready",
          seen=lambda: [flat(t) for t in page.locator(".gb-mv-why").all_inner_texts()])
    page.get_by_role("button", name="Move in", exact=True).click()
    page.wait_for_url(re.compile(r"/apps/move-in\?job=[0-9a-f]+$"))

    def ended():
        titles = [flat(t) for t in page.locator(".gb-mv-job .gb-banner-title").all_inner_texts()]
        return next((t for t in titles if t.startswith("Moved in")), None)

    # A move ends once each app's first deploy answers.
    title = until(ended, 900, "the move to end", seen=lambda: job_steps(page))
    todo = [flat(t) for t in page.locator(".gb-mv-job .gb-mv-notes li").all_inner_texts()]
    return title, job_steps(page), todo


def made_app(gitberth, name):
    row = until(lambda: gitberth.db.one("SELECT * FROM Apps WHERE Name = ?", name), 30, f"the app {name}",
                seen=lambda: [a["Name"] for a in gitberth.db.apps()])
    return gitberth.app(row["Slug"])


def scopes(gitberth, app):
    return {(v["Key"], v["Scope"], bool(v["IsSecret"])) for v in gitberth.db.env_vars(app.id)}


def nowhere_in_gitberth(gitberth, text, since_time):
    """Where text is in Gitberth's data folder (its databases, audit log, deploy logs, keys) or its own log since the
    time: [] when it's nowhere."""
    found = []
    needle = text.encode()
    for root, _, files in os.walk(config.GBDATA):
        for f in files:
            path = os.path.join(root, f)
            try:
                with open(path, "rb") as fh:
                    if needle in fh.read():
                        found.append(path)
            except OSError:
                continue
    if text in gitberth.logs(since=int(since_time) - 2):
        found.append("Gitberth's log")
    return found


# ---- Vercel: the whole way ----

NODE_SERVER = """const http = require("http");
const fs = require("fs");
const path = require("path");
const { Client } = require("pg");

// How many orders the database it's given holds.
async function rows() {
  const client = new Client({ connectionString: process.env.DATABASE_URL });
  await client.connect();
  try {
    return (await client.query("SELECT count(*)::int AS n FROM orders")).rows[0].n;
  } finally {
    await client.end();
  }
}

http.createServer(async (req, res) => {
  const out = { branch: fs.readFileSync(path.join(__dirname, "branch.txt"), "utf8").trim(), stage: process.env.APP_STAGE || null };
  try {
    out.rows = await rows();
  } catch (e) {
    out.error = String(e && e.message || e);
  }
  res.writeHead(200, { "Content-Type": "application/json" });
  res.end(JSON.stringify(out));
}).listen(Number(process.env.PORT || 3000), "0.0.0.0");
"""

NODE_PACKAGE = {"name": "shop", "version": "1.0.0", "private": True, "scripts": {"start": "node server.js"},
                "dependencies": {"pg": "^8.13.0"}}


def vercel_state(token, project, repo, folder, branch, zone, provider, hidden):
    """What the Vercel stand-in knows: the token's own account, and the project as GET /v9/projects/{id} gives it, its
    Sensitive values (hidden) only in its builds."""
    project_id = f"prj_{secrets.token_hex(6)}"
    return project_id, {
        "tokens": [token],
        "user": {"id": "user_e2e", "username": "e2e", "name": "E2E"},
        "teams": [],
        "projects": [{
            "id": project_id, "name": project, "accountId": "user_e2e", "framework": None, "nodeVersion": "22.x",
            "rootDirectory": folder, "installCommand": None, "buildCommand": None, "outputDirectory": None,
            "link": {"type": "github", "org": repo.owner, "repo": repo.name, "repoId": 4242, "productionBranch": branch, "deployHooks": []},
        }],
        "env": {project_id: [
            {"key": "APP_STAGE", "value": "live", "target": ["production"]},
            {"key": "PREVIEW_BANNER", "value": "a preview", "target": ["preview"]},
            {"key": "API_SECRET", "value": hidden["API_SECRET"], "type": "sensitive", "target": ["production", "preview"]},
            {"key": "PREVIEW_TOKEN", "value": hidden["PREVIEW_TOKEN"], "type": "sensitive", "target": ["preview"]},
            {"key": "DATABASE_URL", "value": provider.url, "target": ["production", "preview"]},
            {"key": "DATABASE_URL_UNPOOLED", "value": provider.url, "target": ["production", "preview"]},
            {"key": "PGHOST", "value": provider.name, "target": ["production", "preview"]},
            {"key": "PGDATABASE", "value": PROVIDER_DB, "target": ["production", "preview"]},
        ]},
        "domains": {project_id: [
            {"name": zone, "verified": True},
            {"name": f"www.{zone}", "redirect": zone, "redirectStatusCode": 308, "verified": True},
        ]},
    }


def test_vercel_the_whole_way(page, new_page, gitberth, github, cloudflare, hosts, engine, apps, uniq, scenario):
    first_audit = last_id()
    # A fresh Gitberth has no Postgres server: the project's database is copied into A new Postgres server, which the move
    # sets up first.
    assert not engine.exists(SERVER), "the rig has a Postgres server already: this case copies into a new one"
    provider = Provider(engine, uniq("mv-provider"))
    project = uniq("shop")
    token = uniq("vercel-e2e-token")
    zone = f"{uniq('mv')}.test"
    try:
        provider.start()
        # The repo: the app in web/, its production branch "live" telling which branch it was built from.
        repo = github.create_repo(project, template="", files={
            "README.md": "A shop.\n", "web/package.json": json.dumps(NODE_PACKAGE, indent=2), "web/server.js": NODE_SERVER,
            "web/branch.txt": "main\n"})
        repo.commit({"web/branch.txt": "live\n"}, branch="live", base="main")
        # Its domain and www name on the Cloudflare stand-in, still pointing at Vercel.
        cloudflare.zone(zone)
        cloudflare.add_dns_record(zone, "A", zone, "76.76.21.21", proxied=False)
        cloudflare.add_dns_record(zone, "CNAME", f"www.{zone}", "cname.vercel-dns.com", proxied=False)
        dns_before = sorted((r["id"], r["name"], r["type"], r["content"], r["proxied"]) for r in cloudflare.dns_records(zone) + cloudflare.dns_records(f"www.{zone}"))
        hidden = {"API_SECRET": f"api-{secrets.token_hex(6)}", "PREVIEW_TOKEN": f"preview-{secrets.token_hex(6)}"}
        _, state = vercel_state(token, project, repo, "web", "live", zone, provider, hidden)
        hosts.load("vercel", state)

        with domains_turned_on(gitberth, new_page, cloudflare):
            # ---- the page: host, token, project, review
            open_host(gitberth, page, "Vercel")
            give_token(page, token)
            assert page.locator(".gb-field-error").count() == 0, flat(page.locator(".gb-field-error").inner_text())
            section = review(page, project)
            shown = flat(section.inner_text())
            for words in (project, "Branch", PROVIDER_DB, f"www.{zone}", f"redirects to {zone}", "DNS stays where it is"):
                assert words in shown, f"{words!r} isn't on the review: {shown}"
            # Its Secret values are masked, and nothing of the provider's password is in the page.
            html = page.content()
            assert provider.password not in html and quote(provider.password, safe="") not in html
            assert page.locator("#mv-0-0-branch").input_value() == "live" and page.locator("#mv-0-0-folder").input_value() == "web"
            # The Sensitive values: Vercel gives them to no one, so they're named once above the app's variables, and a .env
            # pasted there fills them (never shown again); Gitberth only read Vercel: nothing was asked of it but GETs.
            missing = section.locator(".gb-mv-svc .gb-mv-missing").first
            said = flat(missing.inner_text())
            assert "API_SECRET" in said and "PREVIEW_TOKEN" in said and "paste a .env" in said, said
            missing.get_by_role("button", name="Paste a .env").click()
            missing.locator("textarea").fill(f"# from my .env\nAPI_SECRET={hidden['API_SECRET']}\nexport PREVIEW_TOKEN=\"{hidden['PREVIEW_TOKEN']}\"\n")
            missing.get_by_role("button", name="Fill in").click()
            until(lambda: missing.locator(".gb-mv-pasted").count() > 0, 30, "the paste's line", seen=lambda: flat(missing.inner_text()))
            assert flat(missing.locator(".gb-mv-pasted").inner_text()).startswith("Filled in API_SECRET and PREVIEW_TOKEN"), flat(missing.inner_text())
            assert page.get_by_label("API_SECRET's value").first.get_attribute("placeholder") == "Filled in from the .env"
            assert all(value not in page.content() for value in hidden.values())
            assert "Vercel's own variables (VERCEL_ENV, VERCEL_URL, VERCEL_GIT_…) aren't copied: Gitberth makes its own on every deploy" in shown, shown
            assert hosts.calls(scenario.seq, "vercel", method="POST") == [] and hosts.calls(scenario.seq, "vercel", method="DELETE") == []
            # Its database: nothing picked, the host's suggestion beside the choice, and Move in waiting for one.
            store = section.locator(f".gb-mv-store[aria-label='{PROVIDER_DB}']")
            assert store.locator(".gb-seg-btn[aria-checked=true]").count() == 0
            assert flat(store.locator(".gb-mv-hint").inner_text()).startswith("Suggested: Copy it here."), flat(store.inner_text())
            assert page.get_by_role("button", name="Move in", exact=True).is_disabled()
            assert flat(page.locator(".gb-mv-why--pick").inner_text()) == f"Pick what happens to {PROVIDER_DB}."
            # Copy it here: a Gitberth with no Postgres server has one place for it, a new one, picked and shown.
            assert pick_database(section, PROVIDER_DB, "Copy it here", where="new") == ["A new Postgres server"]
            said = flat(store.inner_text())
            assert f"Gitberth sets DATABASE_URL of {project} from the new database at every deploy" in said and "DATABASE_URL_UNPOOLED" in said, said
            until(lambda: page.locator(".gb-mv-why--pick").count() == 0, 10, "nothing left to pick")
            title, steps, todo = move(page)
            assert title == "Moved in", (title, steps, todo)
            assert all(state == "done" for state, _ in steps), steps
            assert todo == [], todo
            texts = [text for _, text in steps]
            for wanted in (f"Make {project} (a web app)", "Set up a new Postgres server", f"Database {PROVIDER_DB} (Postgres)", f"Copy the data of {PROVIDER_DB}",
                           f"Add {zone} to {project}", f"www.{zone} redirects to {zone}", f"First deploy of {project}"):
                assert any(t.startswith(wanted) for t in texts), (wanted, texts)
            assert any(t.startswith("Set up a new Postgres server") and f"{SERVER} is set up, and takes connections." in t for t in texts), texts
            assert engine.exists(SERVER) and gitberth.db.setting("databases.defaultServer") == SERVER
            assert page.get_by_role("link", name=f"Open {project}").count() == 1

            # ---- the app: its code, build settings and where it came from
            app = apps.track(made_app(gitberth, project))
            row = gitberth.db.app(app.slug)
            assert (row["Owner"], row["Repo"], row["Branch"], row["Subdirectory"]) == (repo.owner, repo.name, "live", "web"), row
            assert json.loads(row["BuildSettings"]).get("nodeVersion") == "22", row["BuildSettings"]
            moved = json.loads(row["MovedFrom"])
            assert (moved["host"], moved["project"]) == ("Vercel", project), moved
            # Its variables in their scopes; DATABASE_URL is its database's (below), which Gitberth sets at each deploy.
            got = scopes(gitberth, app)
            for wanted in (("APP_STAGE", "Production", False), ("PREVIEW_BANNER", "Preview", False), ("API_SECRET", "All", True),
                           ("PREVIEW_TOKEN", "Preview", True), ("DATABASE_URL_UNPOOLED", "All", True), ("PGHOST", "All", False),
                           ("PGDATABASE", "All", False)):
                assert wanted in got, (wanted, got)
            # Vercel's own aren't the app's: Gitberth sets them on each deploy.
            assert not any(key.startswith("VERCEL") for key, _, _ in got), got

            # ---- its Postgres, on Gitberth's server, with the rows copied
            databases = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", app.id)
            assert [(d["Kind"], d["Variable"], d["Server"]) for d in databases] == [("Postgres", "DATABASE_URL", SERVER)], databases
            database = databases[0]["Name"]
            assert psql(engine, "SELECT count(*) FROM orders", database=database) == ["3"]
            assert psql(engine, "SELECT string_agg(name, ',' ORDER BY id) FROM customers", database=database) == ["Ada,Grace"]
            # Owned by the app's own role, as Import data restores it.
            owner = psql(engine, "SELECT tableowner FROM pg_tables WHERE tablename = 'orders'", database=database)
            assert owner != ["postgres"], owner

            # ---- its domain, added with its www redirect on; DNS still where it was
            domains = gitberth.db.domains(app.id)
            assert [(d["Hostname"], bool(d["RedirectTwin"])) for d in domains] == [(zone, True)], domains
            dns_after = sorted((r["id"], r["name"], r["type"], r["content"], r["proxied"]) for r in cloudflare.dns_records(zone) + cloudflare.dns_records(f"www.{zone}"))
            assert dns_after == dns_before, (dns_before, dns_after)

            # ---- the first deploy, with the data in place
            deploy = gitberth.wait_deploy(app.id, timeout=900)
            assert deploy["Trigger"] == "Created", deploy
            env = engine.env(app.container)
            url = urlsplit(env["DATABASE_URL"])
            assert (url.hostname, url.path.lstrip("/"), url.query) == (SERVER, database, "sslmode=disable"), env["DATABASE_URL"]
            # The same database, the same connection string: pooled or direct, there's no pooler here.
            assert env["DATABASE_URL_UNPOOLED"] == env["DATABASE_URL"]
            assert (env["PGHOST"], env["PGDATABASE"]) == (SERVER, database), env
            assert (env["APP_STAGE"], env["API_SECRET"]) == ("live", hidden["API_SECRET"]), env
            assert "PREVIEW_BANNER" not in env and "PREVIEW_TOKEN" not in env, env
            answer = gitberth.wait_answers(gitberth.lan_url(app.id), "/", timeout=120)
            assert answer == {"branch": "live", "stage": "live", "rows": 3}, answer

        # ---- one line in the audit log, names and counts only
        moved_in = since(first_audit, "action = 'app.moved-in'")
        assert [e["summary"] for e in moved_in] == [f"Moved in {project} from Vercel: 1 app, 1 database, 1 domain."], moved_in

        # ---- the token and the provider's password: nowhere in Gitberth's data or log
        assert nowhere_in_gitberth(gitberth, token, scenario.t0) == []
        assert nowhere_in_gitberth(gitberth, provider.password, scenario.t0) == []
        assert nowhere_in_gitberth(gitberth, quote(provider.password, safe=""), scenario.t0) == []
        for value in hidden.values():
            assert nowhere_in_gitberth(gitberth, value, scenario.t0) == [], value
        # Gitberth asked Vercel with it, and only Vercel.
        asked = hosts.calls(scenario.seq, "vercel")
        assert asked and all(c["status"] == 200 for c in asked), [(c["method"], c["path"], c["status"]) for c in asked]
        assert hosts.calls(scenario.seq) == asked
    finally:
        provider.remove()


# ---- Vercel: an app on Neon's own driver, through Gitberth's Neon stand-in, its build included ----

NEON_APP = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "apps", "neon-driver")


def neon_app_files():
    """The repo of an app on Neon's own driver: tests/e2e/apps/neon-driver as a server in web/ (server.mjs, and build.mjs,
    which reads the database once while it builds), with Neon's driver alone, and no Dockerfile: Gitberth writes it, so
    its build gets the stand-in's certificate."""
    with open(os.path.join(NEON_APP, "package.json"), encoding="utf-8") as f:
        package = json.load(f)
    package["dependencies"] = {"@neondatabase/serverless": package["dependencies"]["@neondatabase/serverless"]}
    files = {"README.md": "A shop on Neon's own driver.\n", "web/package.json": json.dumps(package, indent=2)}
    for name in ("server.mjs", "build.mjs"):
        with open(os.path.join(NEON_APP, name), encoding="utf-8") as f:
            files[f"web/{name}"] = f.read()
    return files


def neon_vercel_state(token, project, repo, pooled, direct, pooled_host, direct_host):
    """The Vercel stand-in's project as Neon's integration leaves it: DATABASE_URL and PGHOST at Neon's pooler, the
    _UNPOOLED ones at its endpoint, for production and previews."""
    project_id = f"prj_{secrets.token_hex(6)}"
    both = ["production", "preview"]
    return {
        "tokens": [token],
        "user": {"id": "user_e2e", "username": "e2e", "name": "E2E"},
        "teams": [],
        "projects": [{
            "id": project_id, "name": project, "accountId": "user_e2e", "framework": None, "nodeVersion": "22.x",
            "rootDirectory": "web", "installCommand": None, "buildCommand": None, "outputDirectory": None,
            "link": {"type": "github", "org": repo.owner, "repo": repo.name, "repoId": 4343, "productionBranch": "main", "deployHooks": []},
        }],
        "env": {project_id: [
            {"key": "DATABASE_URL", "value": pooled, "target": both},
            {"key": "DATABASE_URL_UNPOOLED", "value": direct, "target": both},
            {"key": "PGHOST", "value": pooled_host, "target": both},
            {"key": "PGHOST_UNPOOLED", "value": direct_host, "target": both},
            {"key": "PGDATABASE", "value": PROVIDER_DB, "target": both},
        ]},
        "domains": {project_id: []},
    }


def test_vercel_an_app_on_neons_own_driver_comes_up_through_gitberths_stand_in_build_included(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    name = uniq("mv-neon")
    # Neon's two names for its database, its pooler's and its endpoint's, made up under .internal (never looked up
    # outside Gitberth's network), are the provider's Postgres's there.
    pooled_host, direct_host = f"ep-shop-123456-pooler.{name}.e2e.internal", f"ep-shop-123456.{name}.e2e.internal"
    provider = Provider(engine, name, aliases=[pooled_host, direct_host])
    project = uniq("neonshop")
    token = uniq("vercel-e2e-token")
    stand_in = f"gitberth-neon-{SERVER}"
    try:
        provider.start()
        repo = github.create_repo(project, template="", files=neon_app_files())
        password = quote(provider.password, safe="")
        pooled = f"postgresql://{PROVIDER_USER}:{password}@{pooled_host}:5432/{PROVIDER_DB}?sslmode=disable"
        direct = f"postgresql://{PROVIDER_USER}:{password}@{direct_host}:5432/{PROVIDER_DB}?sslmode=disable"
        hosts.load("vercel", neon_vercel_state(token, project, repo, pooled, direct, pooled_host, direct_host))

        # ---- the page: the owner picks Copy it here, into the server Gitberth has (a new one on a fresh Gitberth)
        open_host(gitberth, page, "Vercel")
        give_token(page, token)
        section = review(page, project)
        store = section.locator(f".gb-mv-store[aria-label='{PROVIDER_DB}']")
        assert store.locator(".gb-seg-btn[aria-checked=true]").count() == 0
        pick_database(section, PROVIDER_DB, "Copy it here", where=SERVER if engine.exists(SERVER) else "new")
        title, steps, todo = move(page)
        assert title == "Moved in", (title, steps, todo)
        assert all(state == "done" for state, _ in steps), steps
        assert todo == [], todo
        # The database's step says the app reaches it through the stand-in, and what was set for it.
        made = next(text for _, text in steps if text.startswith(f"Database {PROVIDER_DB} (Postgres)"))
        assert f"{project} reaches it with Neon's own driver through Gitberth's stand-in for Neon (" in made, made
        for variable in ("DATABASE_URL_UNPOOLED", "PGHOST", "PGHOST_UNPOOLED", "NODE_EXTRA_CA_CERTS"):
            assert variable in made, (variable, made)

        # ---- the app's first deploy: every variable at the stand-in, pooled or direct as it was; the CA mounted
        app = apps.track(made_app(gitberth, project))
        deploy = gitberth.wait_deploy(app.id, timeout=900)
        env = engine.env(app.container)
        database = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", app.id)[0]["Name"]
        pooled_name, direct_name = f"db-pooler.{SERVER}.neon.gitberth.internal", f"db.{SERVER}.neon.gitberth.internal"
        for variable, host in (("DATABASE_URL", pooled_name), ("DATABASE_URL_UNPOOLED", direct_name)):
            url = urlsplit(env[variable])
            assert (url.hostname, url.port, url.path.lstrip("/"), url.query) == (host, 5432, database, "sslmode=disable"), (variable, url.hostname, url.query)
        assert (env["PGHOST"], env["PGHOST_UNPOOLED"], env["NODE_EXTRA_CA_CERTS"]) == (pooled_name, direct_name, "/etc/gitberth/neon-ca.pem"), env
        assert engine.running(stand_in) and engine.labels(stand_in).get("gitberth.helper") == "neon"
        ca = engine.exec(app.container, "cat", "/etc/gitberth/neon-ca.pem")
        assert ca.startswith("-----BEGIN CERTIFICATE-----") and ca.strip() == engine.exec("gitberth", "cat", "/data/neon/ca.crt").strip()
        # Its build had the certificate too, at the same path, from Gitberth's own Dockerfile.
        log = gitberth.deploy_log(deploy["Id"])
        assert "There while it builds too, as build-time values name it: /etc/gitberth/neon-ca.pem." in log, log[-3000:]

        # ---- it answers with the rows, over HTTP and the WebSocket now, and as its build read them
        answer = gitberth.wait_answers(gitberth.lan_url(app.id), "/", timeout=120)
        with open(f"{config.OUT}/move-in-neon-answer.json", "w", encoding="utf-8") as f:
            json.dump(answer, f)
        assert answer == {"http": 3, "ws": "Ada,Grace", "build": {"orders": 3, "customers": "Ada,Grace"}}, answer

        # ---- the provider's password, in the old values the stand-in read: nowhere in Gitberth's data or log
        assert nowhere_in_gitberth(gitberth, provider.password, scenario.t0) == []
        assert nowhere_in_gitberth(gitberth, password, scenario.t0) == []
    finally:
        provider.remove()
        docker("rm", "-fv", stand_in, check=False)


def test_a_wrong_token_is_said_at_the_token_box(page, gitberth, hosts, uniq, scenario):
    hosts.load("vercel", {"tokens": [uniq("vercel-e2e-token")], "user": {"id": "user_e2e", "username": "e2e"}, "projects": []})
    wrong = uniq("not-the-token")
    open_host(gitberth, page, "Vercel")
    give_token(page, wrong)

    said = flat(page.locator(".gb-field-error").inner_text())
    assert said == "Vercel didn't accept the token: it may be mistyped, expired or revoked. Make a new one and paste it here.", said
    # Back at an empty token box, on the token step; the token it was given isn't on the page.
    assert page.locator("#mv-token").input_value() == ""
    assert page.get_by_role("button", name="Continue").is_disabled()
    assert flat(page.locator(".gb-stp[aria-current=step] .gb-stp-t").inner_text()) == "Token"
    assert wrong not in page.content()
    asked = hosts.calls(scenario.seq, "vercel")
    assert [(c["method"], c["status"]) for c in asked] == [("GET", 401)], [(c["method"], c["path"], c["status"]) for c in asked]


# ---- HOST CASES: one project per host, with what that host is known for ----
# Heroku, Netlify, Render, Railway (two services, one naming the other's private name, Postgres's parts) and Fly.io (two
# process groups, secrets typed, the repo typed, Managed Postgres with its dump step) are below, then A repository (no
# host, no token).

HEROKU_FILES = {
    "package.json": json.dumps({"name": "hk-app", "version": "1.0.0", "private": True, "engines": {"node": "22.x"},
                                "scripts": {"start": "node server.js"}}, indent=2),
    "server.js": """const http = require("http");
http.createServer((req, res) => {
  res.writeHead(200, { "Content-Type": "application/json" });
  res.end(JSON.stringify({ process: "web", mode: process.env.APP_MODE || null }));
}).listen(Number(process.env.PORT || 3000), "0.0.0.0");
""",
    "worker.js": """console.log("worker started on", process.env.QUEUE_NAME);
setInterval(() => console.log("worker tick", process.env.QUEUE_NAME), 2000);
""",
    "release.js": 'console.log("release phase ran with", process.env.APP_MODE);\n',
    "Procfile": "web: node server.js\nworker: node worker.js\nrelease: node release.js\n",
}


def test_heroku_a_web_and_a_worker_with_the_release_phase(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    name = uniq("hk")
    token = uniq("heroku-e2e-token")
    repo = github.create_repo(name, template="", files=HEROKU_FILES)
    slug = f"slug-{secrets.token_hex(4)}"
    hosts.load("heroku", {
        "tokens": [token],
        "account": {"email": "owner@example.com", "name": "E2E Owner"},
        "apps": [{"name": name, "buildpack_provided_description": "Node.js"}],
        "formation": {name: [{"type": "web", "quantity": 1, "size": "Basic"}, {"type": "worker", "quantity": 1, "size": "Basic"}]},
        "config_vars": {name: {"APP_MODE": "moved-in", "QUEUE_NAME": "jobs"}},
        "releases": {name: [{"slug": {"id": slug}, "description": "Deploy 1a2b3c4"}]},
        "slugs": {slug: {"process_types": {"web": "node server.js", "worker": "node worker.js", "release": "node release.js"},
                         "commit": "1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b"}},
    })

    open_host(gitberth, page, "Heroku")
    give_token(page, token)
    section = review(page, name)
    shown = flat(section.inner_text())
    assert f"{name}-worker" in shown, shown
    # The release phase is the web app's release command, in its own box on the review (the worker's is empty).
    assert (page.locator("#mv-0-0-release").input_value(), page.locator("#mv-0-1-release").input_value()) == ("node release.js", "")
    # Heroku never says the repo: each app's box asks for it, and Move in waits for them.
    boxes = page.locator(".gb-mv-project input[id$='-repo']")
    assert boxes.count() == 2
    assert page.get_by_role("button", name="Move in", exact=True).is_disabled()
    for box in boxes.all():
        box.fill(repo.url)
        box.blur()
    until(lambda: page.get_by_role("button", name="Move in", exact=True).is_enabled(), 10, "Move in to take the repos",
          seen=lambda: gitberth.banners(page))
    title, steps, todo = move(page)
    assert title == "Moved in", (title, steps, todo)
    assert all(state == "done" for state, _ in steps), steps
    texts = [text for _, text in steps]
    for wanted in (f"Make {name} (a web app)", f"Make {name}-worker (a worker)", f"Release command of {name}",
                   f"First deploy of {name}", f"First deploy of {name}-worker"):
        assert any(t.startswith(wanted) for t in texts), (wanted, texts)

    web = apps.track(made_app(gitberth, name))
    worker = apps.track(made_app(gitberth, f"{name}-worker"))
    web_row, worker_row = gitberth.db.app(web.slug), gitberth.db.app(worker.slug)
    assert json.loads(web_row["BuildSettings"]) == {"process": "web"}, web_row["BuildSettings"]
    assert json.loads(worker_row["BuildSettings"]) == {"process": "worker"}, worker_row["BuildSettings"]
    assert web_row["ReleaseCommand"] == "node release.js" and worker_row["ReleaseCommand"] is None, (web_row["ReleaseCommand"], worker_row["ReleaseCommand"])
    assert json.loads(worker_row["MovedFrom"])["host"] == "Heroku", worker_row["MovedFrom"]
    for app in (web, worker):
        assert {("APP_MODE", "All", False), ("QUEUE_NAME", "All", False)} <= scopes(gitberth, app), scopes(gitberth, app)
    assert gitberth.db.web_port(worker.id) is None, gitberth.db.ports(worker.id)

    # Each runs its own Procfile line; the web app's deploy ran the release phase first.
    web_deploy = gitberth.wait_deploy(web.id, timeout=900)
    log = gitberth.deploy_log(web_deploy["Id"])
    assert "Running the release command in the new version, before it takes over: node release.js" in log, log[-3000:]
    assert "release phase ran with moved-in" in log, log[-3000:]
    answer = gitberth.wait_answers(gitberth.lan_url(web.id), "/", timeout=120)
    assert answer == {"process": "web", "mode": "moved-in"}, answer
    worker_deploy = gitberth.wait_deploy(worker.id, timeout=900)
    assert "release command" not in gitberth.deploy_log(worker_deploy["Id"])
    assert engine.inspect(worker.container)["Config"]["Cmd"] == ["sh", "-c", "node worker.js"]
    until(lambda: "worker tick jobs" in engine.logs(worker.container), 60, "the worker's ticks", seen=lambda: engine.logs(worker.container, tail=10))
    # Read with the token, never refused (an app outside a pipeline is Heroku's 404 for its coupling).
    asked = [(c["method"], c["path"], c["status"]) for c in hosts.calls(scenario.seq, "heroku")]
    assert asked and all(status in (200, 206) or path.endswith("/pipeline-couplings") for _, path, status in asked), asked


# A small Node server (no dependencies) that says what it was given: the scenarios below ask it.
ENV_SERVER = """const http = require("http");
http.createServer((req, res) => {
  const out = {};
  for (const k of ["APP_MODE", "CURRENCY", "MAIL_KEY"]) out[k] = process.env[k] || null;
  out.secretLength = (process.env.SESSION_SECRET || "").length;
  try { out.dbHost = new URL(process.env.DATABASE_URL).hostname; } catch (e) { out.dbHost = null; }
  res.writeHead(200, { "Content-Type": "application/json" });
  res.end(JSON.stringify(out));
}).listen(Number(process.env.PORT || 3000), "0.0.0.0");
"""


def env_package(name):
    return json.dumps({"name": name, "version": "1.0.0", "private": True, "engines": {"node": "22.x"}, "scripts": {"start": "node server.js"}}, indent=2)


def no_redirect(url):
    """(status, Location, body) of a GET whose redirect isn't followed."""
    import urllib.error
    import urllib.request

    class Stay(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, *args, **kwargs):
            return None

    try:
        with urllib.request.build_opener(Stay).open(url, timeout=15) as r:
            return r.status, r.headers.get("Location"), r.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, e.headers.get("Location"), (e.read() or b"").decode("utf-8", "replace")


NETLIFY_TOML = """[build]
  publish = "site"

[[redirects]]
  from = "/old/*"
  to = "/new/:splat"
  status = 301

[[redirects]]
  from = "/hello"
  to = "/hello.html"
  status = 200
"""


def test_netlify_a_site_with_its_variables_and_netlify_tomls_redirects(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    name = uniq("nl")
    token = uniq("netlify-e2e-token")
    repo = github.create_repo(name, template="", files={
        "netlify.toml": NETLIFY_TOML, "site/index.html": "<h1>The shop</h1>\n", "site/hello.html": "<p>hello from a rewrite</p>\n"})
    hosts.load("netlify", {
        "tokens": [token],
        "accounts": [{"name": "E2E", "slug": "e2e"}],
        "sites": [{"name": name, "build_settings": {"repo_url": repo.url, "repo_branch": "main", "dir": "site", "provider": "github"}}],
        "env": {name: [
            {"key": "SITE_STAGE", "scopes": ["builds", "runtime"], "values": [{"context": "production", "value": "live"}]},
            {"key": "SITE_TOKEN", "scopes": ["runtime"], "is_secret": True, "values": [{"context": "production", "value": "never-shown"}]},
        ]},
    })
    typed = f"typed-{secrets.token_hex(4)}"

    open_host(gitberth, page, "Netlify")
    give_token(page, token)
    review(page, name)
    page.get_by_label("SITE_TOKEN's value").fill(typed)
    title, steps, todo = move(page)
    assert title == "Moved in", (title, steps, todo)
    assert all(state == "done" for state, _ in steps), steps
    assert any(t.startswith(f"Make {name} (a site)") for _, t in steps), steps

    app = apps.track(made_app(gitberth, name))
    got = scopes(gitberth, app)
    assert {("SITE_STAGE", "Production", False), ("SITE_TOKEN", "Production", True)} <= got, got
    deploy = gitberth.wait_deploy(app.id, timeout=900)
    log = gitberth.deploy_log(deploy["Id"])
    assert "Routing from netlify.toml: 1 redirect and 1 rewrite." in log, log[-3000:]
    env = engine.env(app.container)
    assert (env["SITE_STAGE"], env["SITE_TOKEN"]) == ("live", typed), env
    # The site, from netlify.toml's publish folder, follows its redirects: a 301 with the splat, a rewrite to a page.
    lan = gitberth.lan_url(app.id)
    until(lambda: no_redirect(lan + "/")[0] == 200, 120, "the site to answer", seen=lambda: no_redirect(lan + "/"))
    assert "The shop" in no_redirect(lan + "/")[2]
    assert no_redirect(lan + "/old/winter/sale")[:2] == (301, "/new/winter/sale"), no_redirect(lan + "/old/winter/sale")
    status, _, body = no_redirect(lan + "/hello")
    assert (status, "hello from a rewrite" in body) == (200, True), (status, body)
    # Read with the token, never refused (a site without Netlify DB is Netlify's 404 for its database).
    asked = [(c["path"], c["status"]) for c in hosts.calls(scenario.seq, "netlify")]
    assert asked and all(status == 200 or path.endswith("/database") for path, status in asked), asked


def test_render_a_web_service_its_cron_job_env_group_and_postgres(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    create_server(gitberth, page, engine)
    until(lambda: gitberth.db.setting("databases.defaultServer") == SERVER, 30, "the Postgres server to be the default")
    name = uniq("rd")
    token = uniq("render-e2e-token")
    repo = github.create_repo(name, template="", files={
        "package.json": env_package(name), "server.js": ENV_SERVER, "jobs/nightly.js": 'console.log("nightly ran");\n'})
    pg_id = f"dpg-{secrets.token_hex(10)}"
    internal = f"postgresql://{name}_user:not-a-real-password@{pg_id}-a/{name}"
    hosts.load("render", {
        "tokens": [token],
        "owners": [{"name": "E2E", "type": "team"}],
        "projects": [{"name": name}],
        "environments": [{"name": "production", "projectId": name}],
        "services": [
            {"type": "web_service", "name": name, "repo": repo.url, "branch": "main", "environmentId": "production",
             "serviceDetails": {"runtime": "node", "envSpecificDetails": {"startCommand": "node server.js"}}},
            {"type": "cron_job", "name": f"{name}-nightly", "repo": repo.url, "branch": "main", "environmentId": "production",
             "serviceDetails": {"runtime": "node", "schedule": "0 3 * * *", "envSpecificDetails": {"startCommand": "node jobs/nightly.js"}}},
        ],
        "env_vars": {name: [{"key": "DATABASE_URL", "value": internal}, {"key": "APP_MODE", "value": "render"}],
                     f"{name}-nightly": [{"key": "DATABASE_URL", "value": internal}]},
        "env_groups": [{"name": f"{name}-settings", "environmentId": "production", "serviceLinks": [name, f"{name}-nightly"],
                        "envVars": [{"key": "CURRENCY", "value": "EUR"}]}],
        "postgres": [{"id": pg_id, "name": f"{name}-db", "environmentId": "production"}],
    })

    open_host(gitberth, page, "Render")
    give_token(page, token)
    section = review(page, name)
    # Its database's address is Render's, out of reach from here: a new empty one takes its place, on the server Gitberth has.
    pick_database(section, f"{name}-db", "Start empty here", where=SERVER)
    title, steps, todo = move(page)
    assert title == "Moved in", (title, steps, todo)
    assert all(state == "done" for state, _ in steps), steps
    assert todo == [], todo

    app = apps.track(made_app(gitberth, name))
    # The cron job: a scheduled command of the app with its code, in a container of its own.
    jobs = gitberth.db.query("SELECT Name, Schedule, Command FROM ScheduledCommands WHERE AppId = ?", app.id)
    assert [(j["Name"], j["Schedule"], j["Command"]) for j in jobs] == [(f"{name}-nightly", "0 3 * * *", "node jobs/nightly.js")], jobs
    # The env group: a shared variable the app picks.
    picked = gitberth.db.query("SELECT v.Key FROM SharedVariables v JOIN SharedVariableApps a ON a.SharedVariableId = v.Id WHERE a.AppId = ?", app.id)
    assert [p["Key"] for p in picked] == ["CURRENCY"], picked
    databases = gitberth.db.query("SELECT Kind, Variable FROM ManagedDatabases WHERE AppId = ?", app.id)
    assert [(d["Kind"], d["Variable"]) for d in databases] == [("Postgres", "DATABASE_URL")], databases
    gitberth.wait_deploy(app.id, timeout=900)
    answer = gitberth.wait_answers(gitberth.lan_url(app.id), "/", timeout=120)
    assert (answer["APP_MODE"], answer["CURRENCY"], answer["dbHost"]) == ("render", "EUR", SERVER), answer


def ref(name):
    """A Railway reference, as its variables are written: ${{Postgres.PGHOST}}."""
    return "${{" + name + "}}"


# Railway's web service: what it was given for its database's parts, and the API's answer, asked by the private name it was given.
RAILWAY_WEB = """const http = require("http");
http.createServer(async (req, res) => {
  const out = { service: "web", apiUrl: process.env.API_URL || null, pg: { host: process.env.PGHOST || null, port: process.env.PGPORT || null,
    user: process.env.PGUSER || null, database: process.env.PGDATABASE || null, password: Boolean(process.env.PGPASSWORD) } };
  try {
    out.api = await (await fetch(process.env.API_URL + "/")).json();
  } catch (e) {
    out.api = String(e && e.message || e);
  }
  res.writeHead(200, { "Content-Type": "application/json" });
  res.end(JSON.stringify(out));
}).listen(Number(process.env.PORT || 3000), "0.0.0.0");
"""

RAILWAY_API = """const http = require("http");
http.createServer((req, res) => {
  let dbHost = null;
  try { dbHost = new URL(process.env.DATABASE_URL).hostname; } catch (e) {}
  res.writeHead(200, { "Content-Type": "application/json" });
  res.end(JSON.stringify({ service: "api", dbHost }));
}).listen(Number(process.env.PORT || 3000), "0.0.0.0");
"""


def test_railway_two_services_one_naming_the_other_and_postgres_by_its_parts(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    create_server(gitberth, page, engine)
    until(lambda: gitberth.db.setting("databases.defaultServer") == SERVER, 30, "the Postgres server to be the default")
    name = uniq("rw")
    token = uniq("railway-e2e-token")
    web_name, api_name = f"{name}-web", f"{name}-api"
    provider = Provider(engine, uniq("mv-provider"))
    try:
        provider.start()
        repo = github.create_repo(name, template="", files={
            "package.json": json.dumps({"name": name, "version": "1.0.0", "private": True, "engines": {"node": "22.x"},
                                        "scripts": {"start": "node web.js"}}, indent=2),
            "web.js": RAILWAY_WEB, "api.js": RAILWAY_API,
            "migrate.js": 'console.log("pre-deploy ran with", process.env.PGHOST, process.env.PGDATABASE);\n'})
        source = {"repo": f"{repo.owner}/{repo.name}", "branch": "main"}
        password = quote(provider.password, safe="")
        hosts.load("railway", {
            "tokens": [token],
            "user": {"name": "E2E", "email": "owner@example.com"},
            "workspaces": [{"name": "E2E"}],
            "projects": [{"name": name, "services": [{"name": web_name}, {"name": api_name}, {"name": "Postgres"}]}],
            "configs": {f"{name}/production": {"services": {
                # The web service reaches the API by its private name, and the database by Postgres's parts.
                web_name: {"source": source, "deploy": {"startCommand": "node web.js", "preDeployCommand": ["node migrate.js"]},
                           "networking": {"serviceDomains": {f"{name}-web-production.up.railway.app": {}}},
                           "variables": {"API_URL": {"value": f"http://{ref(api_name + '.RAILWAY_PRIVATE_DOMAIN')}:{ref(api_name + '.PORT')}"},
                                         **{k: {"value": ref(f"Postgres.{k}")} for k in ("PGHOST", "PGPORT", "PGUSER", "PGPASSWORD", "PGDATABASE")}}},
                api_name: {"source": source, "deploy": {"startCommand": "node api.js"},
                           "variables": {"PORT": {"value": "3000"}, "DATABASE_URL": {"value": ref("Postgres.DATABASE_URL")}}},
                # Railway's Postgres, with Public Access on: its TCP proxy is the provider's Postgres here.
                "Postgres": {"source": {"image": "postgres:17"}, "networking": {"tcpProxies": {"5432": {}}}, "variables": {k: {"value": v} for k, v in {
                    "POSTGRES_USER": PROVIDER_USER, "POSTGRES_PASSWORD": provider.password, "POSTGRES_DB": PROVIDER_DB,
                    "PGUSER": ref("POSTGRES_USER"), "PGPASSWORD": ref("POSTGRES_PASSWORD"), "PGDATABASE": ref("POSTGRES_DB"),
                    "PGHOST": ref("RAILWAY_PRIVATE_DOMAIN"), "PGPORT": "5432",
                    "DATABASE_URL": f"postgresql://{ref('PGUSER')}:{password}@{ref('RAILWAY_PRIVATE_DOMAIN')}:5432/{ref('PGDATABASE')}",
                    "DATABASE_PUBLIC_URL": f"postgresql://{ref('PGUSER')}:{password}@{ref('RAILWAY_TCP_PROXY_DOMAIN')}:{ref('RAILWAY_TCP_PROXY_PORT')}/{ref('PGDATABASE')}",
                }.items()}},
            }}},
            "tcp_proxies": {"Postgres": {"domain": provider.name, "proxyPort": 5432}},
        })

        open_host(gitberth, page, "Railway")
        give_token(page, token)
        section = review(page, name)
        # Copied into the server Gitberth has: Where lists it with A new Postgres server, and nothing is picked until the owner does.
        options = pick_database(section, "Postgres", "Copy it here", where=SERVER)
        assert options[0] == "Pick a server…" and options[-1] == "A new Postgres server", options
        assert any(o.startswith(f"{SERVER} · Postgres 18.") for o in options), options
        title, steps, todo = move(page)
        assert title == "Moved in", (title, steps, todo)
        assert all(state == "done" for state, _ in steps), steps
        assert todo == [], todo
        texts = [text for _, text in steps]
        for wanted in (f"Make {web_name} (a web app)", f"Make {api_name} (a private web app)", f"Release command of {web_name}",
                       "Database Postgres (Postgres)", "Copy the data of Postgres", "Private names"):
            assert any(t.startswith(wanted) for t in texts), (wanted, texts)
        assert not any(t.startswith("Set up a new Postgres server") for t in texts), texts

        web, api = apps.track(made_app(gitberth, web_name)), apps.track(made_app(gitberth, api_name))
        assert any(f"API_URL of {web_name} reaches {api_name} as {api.slug}" in t for t in texts), texts
        web_row, api_row = gitberth.db.app(web.slug), gitberth.db.app(api.slug)
        assert (web_row["ReleaseCommand"], api_row["ReleaseCommand"]) == ("node migrate.js", None), (web_row["ReleaseCommand"], api_row["ReleaseCommand"])
        # The web app's Postgres, with the rows copied through the database's public address.
        databases = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", web.id)
        assert [(d["Kind"], d["Variable"], d["Server"]) for d in databases] == [("Postgres", "DATABASE_URL", SERVER)], databases
        database = databases[0]["Name"]
        assert psql(engine, "SELECT count(*) FROM orders", database=database) == ["3"]

        # Each runs its own start command; the web app's pre-deploy command ran with the new database's parts.
        log = gitberth.deploy_log(gitberth.wait_deploy(web.id, timeout=900)["Id"])
        assert "Running the release command in the new version, before it takes over: node migrate.js" in log, log[-3000:]
        assert f"pre-deploy ran with {SERVER} {database}" in log, log[-3000:]
        gitberth.wait_deploy(api.id, timeout=900)
        env = engine.env(web.container)
        url = urlsplit(env["DATABASE_URL"])
        assert (url.hostname, url.path.lstrip("/")) == (SERVER, database), env["DATABASE_URL"]
        assert urlsplit(engine.env(api.container)["DATABASE_URL"]).hostname == SERVER
        # The web app's PG parts are the new database's, and it reaches the API by the name it has here.
        lan = gitberth.lan_url(web.id)
        answer = until(lambda: (a := get_json(lan + "/")) and isinstance(a.get("api"), dict) and a, 180, "the web app to reach the API",
                       seen=lambda: get(lan + "/"))
        assert answer["pg"] == {"host": SERVER, "port": str(url.port or 5432), "user": url.username, "database": database, "password": True}, answer
        assert (answer["apiUrl"], answer["api"]) == (f"http://{api.slug}:3000", {"service": "api", "dbHost": SERVER}), answer
        asked = [(c.get("operation"), c["status"]) for c in hosts.calls(scenario.seq, "railway")]
        assert asked and all(status == 200 for _, status in asked), asked
    finally:
        provider.remove()


# Fly.io's app: the web process group and the worker share the repo's Dockerfile (as fly launch makes one); each runs its command.
FLY_FILES = {
    "package.json": json.dumps({"name": "fly-app", "version": "1.0.0", "private": True, "engines": {"node": "22.x"},
                                "scripts": {"start": "node server.js"}}, indent=2),
    "Dockerfile": "FROM node:22-slim\nWORKDIR /app\nCOPY . .\nENV NODE_ENV=production PORT=8080\nEXPOSE 8080\nCMD [\"node\", \"server.js\"]\n",
    "server.js": """const http = require("http");
http.createServer((req, res) => {
  let dbHost = null;
  try { dbHost = new URL(process.env.DATABASE_URL).hostname; } catch (e) {}
  res.writeHead(200, { "Content-Type": "application/json" });
  res.end(JSON.stringify({ process: "app", mode: process.env.APP_MODE || null, secret: process.env.SESSION_SECRET || null, dbHost }));
}).listen(Number(process.env.PORT || 3000), "0.0.0.0");
""",
    "worker.js": 'setInterval(() => console.log("worker tick", process.env.APP_MODE), 2000);\n',
    "release.js": 'console.log("release_command ran with", process.env.APP_MODE);\n',
}


def test_fly_an_app_with_two_process_groups_its_secrets_and_managed_postgres(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    create_server(gitberth, page, engine)
    until(lambda: gitberth.db.setting("databases.defaultServer") == SERVER, 30, "the Postgres server to be the default")
    name = uniq("fl")
    token = f"FlyV1 fm2_{uniq('e2e-not-real')}"
    repo = github.create_repo(name, template="", files=FLY_FILES)
    env = {"APP_MODE": "fly", "PRIMARY_REGION": "iad"}
    session = f"session-{secrets.token_hex(6)}"
    hosts.load("fly", {
        "tokens": [token],
        "apps": [{"name": name}],
        # The web machine runs, the worker's stopped: Gitberth reads the secrets inside the running one, and never starts
        # or stops a machine.
        "machines": {name: [
            {"state": "started",
             "config": {"env": dict(env, FLY_PROCESS_GROUP="app"), "init": {"cmd": ["node", "server.js"]}, "metadata": {"fly_process_group": "app"},
                        "services": [{"protocol": "tcp", "internal_port": 8080, "ports": [{"port": 80, "handlers": ["http"]}, {"port": 443, "handlers": ["tls", "http"]}],
                                      "checks": [{"type": "http", "path": "/healthz", "interval": "15s", "timeout": "2s"}]}]}},
            {"state": "stopped",
             "config": {"env": dict(env, FLY_PROCESS_GROUP="worker"), "init": {"cmd": ["node", "worker.js"]}, "metadata": {"fly_process_group": "worker"}}},
        ]},
        "secrets": {name: [{"name": "SESSION_SECRET", "value": session},
                           {"name": "DATABASE_URL", "value": f"postgres://fly-user:not-a-real-password@direct.{secrets.token_hex(4)}.flympg.net:5432/fly-db"}]},
        "ips": {name: [{"ip": "203.0.113.10", "shared": True}]},
        "configs": {name: {"app": name, "primary_region": "iad", "processes": {"app": "node server.js", "worker": "node worker.js"},
                           "deploy": {"release_command": "node release.js"}, "http_service": {"internal_port": 8080, "processes": ["app"]}}},
        "postgres": [{"name": f"{name}-db", "attached_apps": [name]}],
    })

    open_host(gitberth, page, "Fly.io")
    give_token(page, token)
    section = review(page, name)
    shown = flat(section.inner_text())
    # Its Managed Postgres is on Fly's private network: made empty here, with the step to bring its data by hand.
    for words in (f"{name}-worker", f"{name}-db", f"fly mpg proxy {name}-db", "pg_dump --format=custom"):
        assert words in shown, f"{words!r} isn't on the review: {shown}"
    assert section.locator(".gb-mv-store .gb-seg-btn", has_text="Copy").is_disabled()
    assert (page.locator("#mv-0-0-release").input_value(), page.locator("#mv-0-1-release").input_value()) == ("node release.js", "")
    # Its secrets were read inside its web machine: nothing to type. The repo isn't Fly's to say: typed for each app.
    assert page.get_by_label("SESSION_SECRET's value").count() == 0 and session not in page.content()
    assert "Read inside one of the app's machines on Fly.io." in shown, shown
    machines = hosts.state("fly")
    web_machine = machines["machines"][name][0]["id"]
    assert (machines.get("started") or [], machines.get("stopped") or []) == ([], []), (machines.get("started"), machines.get("stopped"))
    assert [m["state"] for m in machines["machines"][name]] == ["started", "stopped"]
    boxes = page.locator(".gb-mv-project input[id$='-repo']")
    assert boxes.count() == 2 and page.get_by_role("button", name="Move in", exact=True).is_disabled()
    for box in boxes.all():
        box.fill(repo.url)
        box.blur()
    # Its Managed Postgres starts empty, on the server Gitberth has: picked, as nothing is for the owner.
    pick_database(section, f"{name}-db", "Start empty here", where=SERVER)
    until(lambda: page.get_by_role("button", name="Move in", exact=True).is_enabled(), 10, "Move in to take the repos",
          seen=lambda: gitberth.banners(page))
    title, steps, todo = move(page)
    assert title == "Moved in", (title, steps, todo)
    assert all(state == "done" for state, _ in steps), steps
    texts = [text for _, text in steps]
    for wanted in (f"Make {name} (a web app)", f"Make {name}-worker (a worker)", f"Release command of {name}", f"Database {name}-db (Postgres)",
                   f"First deploy of {name}", f"First deploy of {name}-worker"):
        assert any(t.startswith(wanted) for t in texts), (wanted, texts)
    assert not any(t.startswith("Copy the data") for t in texts), texts
    # Left for you: its data, by a dump.
    assert len(todo) == 1 and f"{name}-db starts empty" in todo[0] and "Import data" in todo[0], todo

    web, worker = apps.track(made_app(gitberth, name)), apps.track(made_app(gitberth, f"{name}-worker"))
    web_row, worker_row = gitberth.db.app(web.slug), gitberth.db.app(worker.slug)
    assert (web_row["ReleaseCommand"], worker_row["ReleaseCommand"]) == ("node release.js", None), (web_row["ReleaseCommand"], worker_row["ReleaseCommand"])
    assert (web_row["HealthCheckPath"], gitberth.db.web_port(web.id)["ContainerPort"]) == ("/healthz", 8080), web_row
    assert gitberth.db.web_port(worker.id) is None, gitberth.db.ports(worker.id)
    for app in (web, worker):
        got = scopes(gitberth, app)
        assert {("APP_MODE", "All", False), ("SESSION_SECRET", "All", True)} <= got and not any(k.startswith("FLY_") for k, _, _ in got), got
    # Its database: made empty on Gitberth's server, under the DATABASE_URL Fly attached it by.
    databases = gitberth.db.query("SELECT * FROM ManagedDatabases WHERE AppId = ?", web.id)
    assert [(d["Kind"], d["Variable"], d["Server"]) for d in databases] == [("Postgres", "DATABASE_URL", SERVER)], databases
    assert psql(engine, "SELECT count(*) FROM pg_tables WHERE schemaname = 'public'", database=databases[0]["Name"]) == ["0"]

    # The web app runs its group's command in place of the Dockerfile's, after the release command.
    log = gitberth.deploy_log(gitberth.wait_deploy(web.id, timeout=900)["Id"])
    assert "Running the release command in the new version, before it takes over: node release.js" in log, log[-3000:]
    assert "release_command ran with fly" in log, log[-3000:]
    answer = gitberth.wait_answers(gitberth.lan_url(web.id), "/", timeout=120)
    assert answer == {"process": "app", "mode": "fly", "secret": session, "dbHost": SERVER}, answer
    gitberth.wait_deploy(worker.id, timeout=900)
    assert engine.inspect(worker.container)["Config"]["Cmd"] == ["sh", "-c", "node worker.js"]
    until(lambda: "worker tick fly" in engine.logs(worker.container), 60, "the worker's ticks", seen=lambda: engine.logs(worker.container, tail=10))
    assert urlsplit(engine.env(worker.container)["DATABASE_URL"]).hostname == SERVER
    asked = [(c["path"], c["status"]) for c in hosts.calls(scenario.seq, "fly")]
    assert asked and all(status == 200 for _, status in asked), asked
    # In the running web machine only: env run in it, and nothing started or stopped.
    assert [path.removeprefix(f"/v1/apps/{name}/machines/{web_machine}") for path, _ in asked if "/machines/" in path] == ["/exec"], asked
    assert nowhere_in_gitberth(gitberth, session, scenario.t0) == []


def test_a_repository_a_blueprint_moved_in_with_no_token(page, gitberth, github, hosts, engine, apps, uniq, scenario):
    create_server(gitberth, page, engine)
    until(lambda: gitberth.db.setting("databases.defaultServer") == SERVER, 30, "the Postgres server to be the default")
    name = uniq("bp")
    blueprint = f"""services:
  - type: web
    name: {name}-web
    runtime: node
    startCommand: node server.js
    envVars:
      - key: DATABASE_URL
        fromDatabase:
          name: {name}-db
          property: connectionString
      - key: SESSION_SECRET
        generateValue: true
      - key: MAIL_KEY
        sync: false
      - key: APP_MODE
        value: blueprint
databases:
  - name: {name}-db
"""
    repo = github.create_repo(name, template="", files={"render.yaml": blueprint, "package.json": env_package(name), "server.js": ENV_SERVER})
    typed = f"typed-{secrets.token_hex(4)}"

    gitberth.open(page, "/apps/new")
    page.get_by_role("link", name=re.compile(r"^No token\? Read a repo's host files")).click()
    page.wait_for_url(re.compile(r"/apps/move-in\?host=repo$"))
    page.locator("#mv-repo").fill(repo.url)
    page.get_by_role("button", name="Continue").click()
    # One branch: read at once, straight to the review.
    page.locator(".gb-mv-project").first.wait_for(timeout=120_000)
    section = page.locator(".gb-mv-project").first
    shown = flat(section.inner_text())
    assert "Read from the repo's render.yaml on main." in shown, shown
    page.get_by_label("MAIL_KEY's value").fill(typed)
    # The Blueprint's database: started empty on the server Gitberth has.
    pick_database(section, f"{name}-db", "Start empty here", where=SERVER)
    title, steps, todo = move(page)
    assert title == "Moved in", (title, steps, todo)
    assert all(state == "done" for state, _ in steps), steps

    app = apps.track(made_app(gitberth, f"{name}-web"))
    row = gitberth.db.app(app.slug)
    assert (row["Owner"], row["Repo"], row["Branch"]) == (repo.owner, repo.name, "main"), row
    moved = json.loads(row["MovedFrom"])
    assert (moved["host"], moved["project"]) == ("Repo", name), moved
    databases = gitberth.db.query("SELECT Kind, Variable FROM ManagedDatabases WHERE AppId = ?", app.id)
    assert [(d["Kind"], d["Variable"]) for d in databases] == [("Postgres", "DATABASE_URL")], databases
    gitberth.wait_deploy(app.id, timeout=900)
    answer = gitberth.wait_answers(gitberth.lan_url(app.id), "/", timeout=120)
    # Its value typed on the review, one render.yaml has Render generate made here, its database Gitberth's.
    assert (answer["APP_MODE"], answer["MAIL_KEY"], answer["secretLength"], answer["dbHost"]) == ("blueprint", typed, 64, SERVER), answer
    moved_in = [e["summary"] for e in since(0, "action = 'app.moved-in'") if name in e["summary"]]
    assert moved_in == [f"Moved in {name} from a repository: 1 app, 1 database, 0 domains."], moved_in
    # No host was asked anything: only the repo, through Git.
    assert hosts.calls(scenario.seq) == []
