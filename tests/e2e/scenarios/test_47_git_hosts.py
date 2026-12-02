"""Scenario 47 (builder A): any Git host. A real Forgejo runs in the rig's engine (on the rig's network, as
http://gbe2e-forgejo:3000); Bitbucket is the stand-in's (bitbucket.org, api.bitbucket.org); a plain Git server is the
stand-in's git.e2e.test (smart HTTP, a user and password).

- Settings › Git hosts adds each: Forgejo with its token (Gitberth asks what it is and who the token is: "Forgejo"),
  Bitbucket with an API token and the account's email, and the Git server by its host name with a user and password. No
  secret is in the list's settings row, nor in the page read again.
- New app makes an app from a private repository on each, cloned with that host's credentials; the apps are kept as
  gitea:<instance>/<owner>, bitbucket:<workspace> and git:<url>.
- A push deploys each again: the plain Git server's through the watcher's git ls-remote; Forgejo's and Bitbucket's at once,
  through the webhook Gitberth added there (signed with a secret of its own for each host, through Cloudflare and the
  tunnel's /hooks/gitea/<id> and /hooks/bitbucket routes), with the watcher looking only once a minute.
- The variables kept with the repo: a Forgejo repo's Actions variable reaches its app (and one saved from the
  Environment tab's Stored in Forgejo card reaches it at the next deploy), a Bitbucket repo's repository variable too;
  Forgejo's Actions secret and Bitbucket's secured variable can't be read, so no app gets them, and the deploy log says so.
- A Forgejo pull request gets a preview built from refs/pull/<n>/head, Gitberth's one comment on it says Ready, and its
  commit has Gitberth's statuses. One pushed for review (AGit: refs/for/main/<topic>, no fork and no branch) is someone
  else's code: it gets no preview while forks are off (security review 1).
- A Bitbucket pull request from a fork gets a preview once the app allows forks: its branch is read from the fork, with
  Bitbucket's sign-in, and built from there; it gets the app's plain variables but not its secret one (forks' previews get
  no secrets unless the app gives them), Gitberth's comment, and no build status on the fork's commit.
- A plain Git server over ssh (sshd and git in the rig): Gitberth's SSH key added there, an app cloned over ssh (the
  server's host key pinned), the server's own webhook installed as its post-receive hook from Settings › Git hosts, so a
  push deploys at once (Push on <server>); then a new host key is refused, and once it's forgotten the next deploy pins
  the new one.

Left to the unit tests (GitHostTests, GitHostLeftoversTests): every URL form, the SSH key pair, refusals' words, the
webhook endpoints' 401/429/204 and each repo's own webhook secret, Bitbucket's build statuses and webhook UUIDs.
"""
import base64
import contextlib
import io
import json
import os
import re
import secrets
import tarfile
import urllib.error
import urllib.request

import pytest

from e2e.engine import RIG_NETWORK, STANDIN, docker
from e2e.github_reports import set_variables, wait_deployment
from e2e.wait import stays, until
from test_02_pull_request_previews import own_apps, unique
from test_12_commit_statuses import domains_turned_on
from test_14_instant_deploys import instant_deploys

SECTION = "#git-hosts"
FORGEJO = "gbe2e-forgejo"
# Forgejo's long-term support release, as Codeberg publishes it.
FORGEJO_IMAGE = "codeberg.org/forgejo/forgejo:11"
FORGEJO_URL = f"http://{FORGEJO}:3000"
ADMIN = "e2e-admin"
TEMPLATE = "/e2e/apps/testapp"
MARKER = "<!-- gitberth:preview -->"
SLOW_POLL = 60
# A plain Git server over ssh: Alpine's sshd and git on the rig's own Python image (kept between runs), the user git with
# git-shell, repositories under /home/git. Its address on the rig's network is its name.
SSH_SERVER = "gbe2e-sshgit"
SSH_SETUP = r"""set -e
apk add --no-cache -q openssh-server git
ssh-keygen -A >/dev/null
adduser -D -h /home/git -s /usr/bin/git-shell git
echo "git:$(head -c 18 /dev/urandom | base64)" | chpasswd >/dev/null 2>&1
mkdir -p /home/git/.ssh /home/git/team
touch /home/git/.ssh/authorized_keys
chmod 700 /home/git/.ssh && chmod 600 /home/git/.ssh/authorized_keys
chown -R git:git /home/git
printf 'PasswordAuthentication no\nKbdInteractiveAuthentication no\nPermitRootLogin no\nAllowUsers git\n' >> /etc/ssh/sshd_config
exec /usr/sbin/sshd -D -e"""


def flat(text):
    return " ".join((text or "").split())


# ---- a real Forgejo in the rig ----

class Forgejo:
    """Forgejo's API as the scenario calls it, with the admin's token."""

    def __init__(self, token):
        self.token = token

    def api(self, verb, path, body=None, ok=(200, 201, 204)):
        data = None if body is None else json.dumps(body).encode()
        req = urllib.request.Request(f"{FORGEJO_URL}/api/v1/{path.lstrip('/')}", data=data, method=verb,
                                     headers={"Authorization": f"token {self.token}", "Content-Type": "application/json", "User-Agent": "gbe2e-runner"})
        try:
            with urllib.request.urlopen(req, timeout=30) as r:
                text = r.read().decode()
                status = r.status
        except urllib.error.HTTPError as e:
            text, status = e.read().decode("utf-8", "replace"), e.code
        assert status in ok, f"Forgejo answered {status} to {verb} {path}: {text[:400]}"
        return json.loads(text) if text.strip() else None

    def create_repo(self, name, files):
        self.api("POST", "user/repos", {"name": name, "private": True, "auto_init": True, "default_branch": "main", "readme": "Default"})
        self.change(name, files, "The app", branch="main")
        return f"{FORGEJO_URL}/{ADMIN}/{name}"

    def change(self, name, files, message, branch="main", new_branch=None):
        """One commit with these files made (Forgejo's ChangeFiles API, which fires its push webhook as a push does)."""
        ops = [{"operation": "create", "path": p, "content": base64.b64encode(c if isinstance(c, bytes) else c.encode()).decode()} for p, c in files.items()]
        body = {"files": ops, "message": message, "branch": branch}
        if new_branch:
            body["new_branch"] = new_branch
        out = self.api("POST", f"repos/{ADMIN}/{name}/contents", body)
        return out["commit"]["sha"]

    def branch_sha(self, name, branch="main"):
        return self.api("GET", f"repos/{ADMIN}/{name}/branches/{branch}")["commit"]["id"]

    def push_for_review(self, name, topic, message):
        """A pull request pushed for review (AGit: git push origin HEAD:refs/for/main/<topic>), which anyone who can read
        the repo can open, without a fork or a branch: one commit, made with git inside Forgejo's container (the token goes
        on stdin, never on a command line). Returns the pull request as the API lists it."""
        script = ('set -e; read -r t; d=$(mktemp -d); cd "$d"; '
                  f'git clone -q "http://{ADMIN}:$t@localhost:3000/{ADMIN}/{name}.git" r; cd r; '
                  f'echo "{message}" > review.txt; git add review.txt; '
                  f'git -c user.name=e2e -c user.email=e2e@example.com commit -q -m "{message}"; '
                  f'git push -q origin "HEAD:refs/for/main/{topic}"; cd /; rm -rf "$d"')
        docker("exec", "-i", FORGEJO, "sh", "-c", script, input=self.token + "\n", timeout=60)
        pulls = self.api("GET", f"repos/{ADMIN}/{name}/pulls?state=open")
        made = next((p for p in pulls if p["title"] == message), None)
        assert made, f"Forgejo made no pull request of the push for review: {[p['title'] for p in pulls]}"
        return made


def template_files():
    out = {}
    for d, _, names in os.walk(TEMPLATE):
        for n in names:
            full = os.path.join(d, n)
            with open(full, "rb") as f:
                out[os.path.relpath(full, TEMPLATE).replace(os.sep, "/")] = f.read()
    return out


@contextlib.contextmanager
def forgejo_running(hook_host):
    """Forgejo, with an admin and a token of its own, on the rig's network; deliveries to the webhook host name go to the
    stand-in (Cloudflare's edge), whose certificate Forgejo is told not to check. Removed afterwards with its volume."""
    standin_ip = json.loads(docker("container", "inspect", STANDIN))[0]["NetworkSettings"]["Networks"][RIG_NETWORK]["IPAddress"]
    docker("rm", "-fv", FORGEJO, check=False)
    docker("run", "-d", "--name", FORGEJO, "--network", RIG_NETWORK, "--label", "gbe2e.part=forgejo", "--add-host", f"{hook_host}:{standin_ip}",
           "-e", "FORGEJO__security__INSTALL_LOCK=true", "-e", f"FORGEJO__server__ROOT_URL={FORGEJO_URL}/", "-e", f"FORGEJO__server__DOMAIN={FORGEJO}",
           "-e", "FORGEJO__server__HTTP_PORT=3000", "-e", "FORGEJO__server__DISABLE_SSH=true", "-e", "FORGEJO__database__DB_TYPE=sqlite3",
           "-e", "FORGEJO__webhook__ALLOWED_HOST_LIST=*", "-e", "FORGEJO__webhook__SKIP_TLS_VERIFY=true", "-e", "FORGEJO__service__DISABLE_REGISTRATION=true",
           "-e", "FORGEJO__repository__DEFAULT_BRANCH=main", "-e", "FORGEJO__log__LEVEL=Warn", FORGEJO_IMAGE, timeout=600)
    try:
        def up():
            try:
                with urllib.request.urlopen(f"{FORGEJO_URL}/api/v1/version", timeout=5) as r:
                    return r.status == 200
            except (urllib.error.URLError, OSError):
                return False
        until(up, 120, "Forgejo to answer", seen=lambda: docker("logs", "--tail", "20", FORGEJO, check=False))
        password = secrets.token_urlsafe(12)
        docker("exec", "-u", "git", FORGEJO, "forgejo", "admin", "user", "create", "--admin", "--username", ADMIN, "--password", password,
               "--email", f"{ADMIN}@example.com", "--must-change-password=false")
        token = docker("exec", "-u", "git", FORGEJO, "forgejo", "admin", "user", "generate-access-token", "--username", ADMIN,
                       "--token-name", "gitberth", "--scopes", "all", "--raw").strip().splitlines()[-1].strip()
        yield Forgejo(token)
    finally:
        docker("rm", "-fv", FORGEJO, check=False)


# ---- a plain Git server over ssh in the rig ----

@contextlib.contextmanager
def ssh_git_server(engine):
    """sshd and git in a container of their own on the rig's network, as a Git server on a LAN is. Removed afterwards."""
    docker("rm", "-fv", SSH_SERVER, check=False)
    docker("run", "-d", "--name", SSH_SERVER, "--network", RIG_NETWORK, "--label", "gbe2e.part=sshgit", "python:3.12-alpine", "sh", "-c", SSH_SETUP,
           timeout=300)
    try:
        until(lambda: "Server listening" in engine.logs(SSH_SERVER), 120, "the ssh server to listen", seen=lambda: engine.logs(SSH_SERVER, tail=20))
        yield
    finally:
        docker("rm", "-fv", SSH_SERVER, check=False)


def on_ssh_server(script, stdin="", user=None):
    """A shell script in the ssh server's container (as the user git with user="git"); returns what it printed."""
    run = ["su", "-s", "/bin/sh", user, "-c", script] if user else ["sh", "-c", script]
    return docker("exec", "-i", SSH_SERVER, *run, input=stdin, timeout=120)


def tar_b64(files):
    """The files as a tar archive (folders first), in base64, for a script on the server to unpack from its stdin."""
    out = io.BytesIO()
    with tarfile.open(fileobj=out, mode="w") as tar:
        folders = sorted({"/".join(rel.split("/")[:i]) for rel in files for i in range(1, rel.count("/") + 1)})
        for folder in folders:
            info = tarfile.TarInfo(folder)
            info.type, info.mode = tarfile.DIRTYPE, 0o755
            tar.addfile(info)
        for rel, content in files.items():
            data = content if isinstance(content, bytes) else content.encode()
            info = tarfile.TarInfo(rel)
            info.size, info.mode = len(data), 0o644
            tar.addfile(info, io.BytesIO(data))
    return base64.b64encode(out.getvalue()).decode()


def ssh_repo(path, files):
    """A bare repo at /home/git/<path>.git with one commit of the files, made by the user git."""
    on_ssh_server(f'set -e; d=$(mktemp -d); base64 -d | tar -xf - -C "$d"; cd "$d"; git init -q -b main; git add -A; '
                  f'git -c user.name=e2e -c user.email=e2e@example.com commit -q -m "The app"; git init -q --bare -b main /home/git/{path}.git; '
                  f'git push -q /home/git/{path}.git HEAD:refs/heads/main; cd /; rm -rf "$d"', stdin=tar_b64(files), user="git")


def ssh_push(path, files, message):
    """A push to the repo on the server, by the user git, as someone's push lands there: its post-receive hook runs.
    Returns the new commit."""
    out = on_ssh_server(f'set -e; d=$(mktemp -d); git clone -q /home/git/{path}.git "$d/w"; base64 -d | tar -xf - -C "$d/w"; cd "$d/w"; git add -A; '
                        f'git -c user.name=e2e -c user.email=e2e@example.com commit -q -m "{message}"; git push -q origin HEAD:main; '
                        f'git rev-parse HEAD; cd /; rm -rf "$d"', stdin=tar_b64(files), user="git")
    return out.strip().splitlines()[-1]


# ---- Settings › Git hosts ----

def open_hosts(gitberth, page):
    gitberth.open(page, "/settings")
    section = page.locator(SECTION)
    section.wait_for()
    return section


def add_host(gitberth, page, kind, fields, button="Check and save"):
    """Add a host, its kind picked and its fields filled; returns what the snackbar said."""
    section = open_hosts(gitberth, page)
    section.get_by_role("button", name="Add a host").click()
    section.get_by_role("radio", name=kind).click()
    for box, value in fields.items():
        section.locator(box).fill(value)
    section.get_by_role("button", name=button, exact=True).click()
    return flat(gitberth.snackbar(page, "Saved|refused|didn't|Give"))


def remove_hosts(gitberth, page):
    """Every host in Settings › Git hosts removed, its confirm answered."""
    section = open_hosts(gitberth, page)
    while section.get_by_role("button", name="Remove", exact=True).count() > 0:
        section.get_by_role("button", name="Remove", exact=True).first.click()
        gitberth.confirm(page, "Remove")
        gitberth.snackbar(page, "is removed")


def rows(page):
    return [flat(t) for t in page.locator(f"{SECTION} .gb-regrow").all_inner_texts()]


def quiet_look(standins, repo, since, quiet=3):
    """The watcher's first look at the Bitbucket repo (its git ls-remote) after the marker, or the one after it when another
    follows within `quiet` seconds (a pass under way when the interval was saved looks once more right after): from the
    look this returns, the next poll is a whole interval away."""
    def looks(after):
        return standins.calls(since=after, kind="bitbucket-git", repo=repo, ls_remote=True)
    looked = until(lambda: (looks(since) or [None])[0], SLOW_POLL + 30, "the watcher's next look")
    for _ in range(5):
        try:
            stays(lambda: not looks(looked["seq"]), quiet, "the watcher to stay away for a minute")
            return looked
        except AssertionError:
            looked = looks(looked["seq"])[-1]
    raise AssertionError(f"the watcher kept looking, though it was set to look every {SLOW_POLL} seconds")


def deploys(gitberth, app_id, after):
    return gitberth.db.query("SELECT Id, Trigger, Status, CommitSha FROM Deployments WHERE AppId = ? AND Id > ? ORDER BY Id", app_id, after)


def wait_deploy_of(gitberth, app_id, sha, after, timeout=300):
    """The app's deploy of this commit (after deployment `after`), over and succeeded."""
    d = until(lambda: next((x for x in deploys(gitberth, app_id, after) if x["CommitSha"] == sha and x["Status"] in ("Succeeded", "Failed", "RolledBack", "Cancelled")), None),
              timeout, f"a deploy of {sha[:7]} of app {app_id}", seen=lambda: deploys(gitberth, app_id, after))
    assert d["Status"] == "Succeeded", f"deploy #{d['Id']} ended {d['Status']}: {gitberth.deploy_log(d['Id'], tail=30)}"
    return d


# ---- the world: three hosts, an app on each ----

@pytest.fixture(scope="module")
def world(gitberth, standins, cloudflare):
    zone = f"{unique('gh')}.test"
    hook_host = f"hooks.{zone}"
    cloudflare.zone(zone)
    with forgejo_running(hook_host) as forgejo, own_apps(gitberth, standins, "githosts") as (page, made):
        try:
            # Bitbucket: an account with an API token, and a private repo of its workspace.
            bb_user = f"e2e-{secrets.token_hex(2)}"
            bb = standins.api("POST", "/bitbucket/tokens", {"username": bb_user, "email": f"{bb_user}@example.com", "kind": "api_token"})
            plain_password = secrets.token_urlsafe(10)
            yield type("World", (), dict(forgejo=forgejo, zone=zone, hook_host=hook_host, page=page, made=made, bb=bb, bb_user=bb_user,
                                         plain_password=plain_password))
        finally:
            with contextlib.suppress(Exception):
                remove_hosts(gitberth, page)


def test_settings_adds_forgejo_bitbucket_and_a_git_server_and_never_shows_a_secret(world, page, gitberth):
    w = world
    said = add_host(gitberth, page, "Forgejo or Gitea", {"#gh-address": FORGEJO_URL, "#gh-token": w.forgejo.token})
    assert said.startswith(f"Saved: Forgejo at {FORGEJO}:3000 (Forgejo "), said
    said = add_host(gitberth, page, "Bitbucket", {"#gh-bb-user": w.bb["email"], "#gh-bb-secret": w.bb["secret"]})
    assert said == f"Saved: Bitbucket took the token, which is {w.bb_user}'s.", said
    said = add_host(gitberth, page, "Another Git server", {"#gh-server": "git.e2e.test", "#gh-user": "deploy", "#gh-password": w.plain_password}, button="Save")
    assert said == "Saved.", said

    page.reload()
    gitberth.wait_ready(page)
    page.locator(f"{SECTION} .gb-regrow").nth(2).wait_for()
    listed = rows(page)
    assert any(r.startswith(f"Forgejo at {FORGEJO}:3000") and f"token for {ADMIN}" in r for r in listed), listed
    assert any(r.startswith("Bitbucket") and f"token for {w.bb_user}" in r for r in listed), listed
    assert any(r.startswith("git.e2e.test") and "https as deploy" in r for r in listed), listed
    # No secret on the page, nor in the list's settings row; each is a row of its own, encrypted.
    html = page.content()
    stored = gitberth.db.setting("githosts.list")
    hosts = json.loads(stored)
    assert [h["kind"] for h in hosts] == ["Gitea", "Bitbucket", "Plain"], stored
    assert hosts[0]["flavor"] == "Forgejo", hosts[0]
    for secret in (w.forgejo.token, w.bb["secret"], w.plain_password):
        assert secret not in html, "a Git host's secret is on the page"
        assert secret not in stored, "a Git host's secret is in its list"
        for h in hosts:
            assert secret not in (gitberth.db.setting(f"githosts.{h['id']}.secret") or ""), "a Git host's secret is stored as it is"
    assert not gitberth.errors(page), gitberth.errors(page)


def test_an_app_on_each_host_deploys_and_a_push_deploys_it_again(world, page, new_page, gitberth, standins, cloudflare):
    w = world
    files = template_files()
    # ---- Forgejo: a private repo, cloned with the instance's token.
    fj_name = unique("fj")
    fj_url = w.forgejo.create_repo(fj_name, {**files, "marker.txt": "forgejo v1"})
    # The repo's Actions variable and secret, as someone set them in Forgejo: the app gets the variable, never the secret.
    w.forgejo.api("POST", f"repos/{ADMIN}/{fj_name}/actions/variables/E2E_FROM_FORGEJO", {"value": "from forgejo"})
    w.forgejo.api("PUT", f"repos/{ADMIN}/{fj_name}/actions/secrets/E2E_FORGEJO_SECRET", {"data": "made-up-secret"})
    fj = w.made.track(gitberth.create_git_app(w.page, fj_url))
    first = gitberth.wait_deploy(fj.id, timeout=420)
    row = gitberth.db.app(fj.slug)
    assert (row["Owner"], row["Repo"]) == (f"gitea:{FORGEJO_URL}/{ADMIN}", fj_name), row
    assert first["CommitSha"] == w.forgejo.branch_sha(fj_name)
    log = gitberth.deploy_log(first["Id"])
    assert "Using 1 variable from the repo's Forgejo settings" in log, log
    assert ("Not used from Forgejo: the Actions secret E2E_FORGEJO_SECRET. Forgejo never gives a secret's value out, so set it on the app's "
            "Environment tab, marked Secret.") in log, log
    env = gitberth.engine.env(fj.container)
    assert env.get("E2E_FROM_FORGEJO") == "from forgejo" and "E2E_FORGEJO_SECRET" not in env, sorted(env)

    # ---- The Environment tab's Stored in Forgejo card: the variable, the secret by name, and a new one saved to Forgejo
    # (in capitals, as Forgejo keeps names), which the app gets with its next deploy (the push below).
    gitberth.open(page, f"/apps/{fj.key}/environment")
    stored = page.locator(".gb-card", has_text="Stored in Forgejo")
    stored.wait_for()
    until(lambda: stored.locator(".gb-repo-var").count() >= 1, 30, "the repo's variables listed", seen=stored.inner_text)
    assert [flat(t) for t in stored.locator(".gb-repo-var-name").all_inner_texts()] == ["E2E_FROM_FORGEJO"], stored.inner_text()
    assert "Actions secrets in Forgejo, which no app gets: E2E_FORGEJO_SECRET." in flat(stored.inner_text()), stored.inner_text()
    stored.get_by_label("Name", exact=True).fill("e2e_saved")
    stored.get_by_label("Value", exact=True).fill("saved from gitberth")
    until(lambda: "Saved as E2E_SAVED: Forgejo keeps names in capitals." in flat(stored.inner_text()), 15, "the capitals' hint", seen=stored.inner_text)
    stored.get_by_role("button", name="Save to Forgejo").click()
    said = flat(gitberth.snackbar(page, "^Saved E2E_SAVED"))
    assert said == "Saved E2E_SAVED to Forgejo. Deploy the app to use it.", said
    assert w.forgejo.api("GET", f"repos/{ADMIN}/{fj_name}/actions/variables/E2E_SAVED")["data"] == "saved from gitberth"

    # ---- Bitbucket: a private repo of the account's workspace, with a repository variable and a secured one.
    bb_name = unique("bb")
    standins.api("POST", "/bitbucket/repos", {"full_name": f"{w.bb_user}/{bb_name}", "members": [w.bb_user], "template": "testapp", "private": True,
                                              "files": {"marker.txt": "bitbucket v1"}})
    standins.api("POST", f"/bitbucket/repos/{w.bb_user}/{bb_name}/variables", {"key": "E2E_FROM_BITBUCKET", "value": "from bitbucket"})
    standins.api("POST", f"/bitbucket/repos/{w.bb_user}/{bb_name}/variables", {"key": "E2E_BB_SECURED", "value": "made-up-secured", "secured": True})
    bb = w.made.track(gitberth.create_git_app(w.page, f"https://bitbucket.org/{w.bb_user}/{bb_name}"))
    bb_first = gitberth.wait_deploy(bb.id, timeout=420)
    assert (gitberth.db.app(bb.slug)["Owner"], gitberth.db.app(bb.slug)["Repo"]) == (f"bitbucket:{w.bb_user}", bb_name)
    pulled = standins.calls(since=0, kind="bitbucket-git", repo=f"{w.bb_user}/{bb_name}")
    assert pulled and all(c.get("git_user") == w.bb_user for c in pulled if c["status"] == 200), [(c["path"], c["status"]) for c in pulled]
    log = gitberth.deploy_log(bb_first["Id"])
    assert "Using 1 variable from the repo's Bitbucket settings" in log, log
    assert ("Not used from Bitbucket: E2E_BB_SECURED, secured there. Bitbucket never gives a secured value out, so set it on the app's "
            "Environment tab, marked Secret.") in log, log
    env = gitberth.engine.env(bb.container)
    assert env.get("E2E_FROM_BITBUCKET") == "from bitbucket" and "E2E_BB_SECURED" not in env, sorted(env)

    # ---- A plain Git server, with a user and password; a push is found by git ls-remote.
    plain_path = f"team/{unique('pg')}"
    made = standins.api("POST", "/plaingit/repos", {"path": plain_path, "template": "testapp", "user": "deploy", "password": w.plain_password,
                                                     "files": {"marker.txt": "plain v1"}})
    pg = w.made.track(gitberth.create_git_app(w.page, made["url"]))
    pg_first = gitberth.wait_deploy(pg.id, timeout=420)
    assert gitberth.db.app(pg.slug)["Owner"] == f"git:{made['url']}"
    pushed = standins.api("POST", "/plaingit/commits", {"path": plain_path, "files": {"marker.txt": "plain v2"}, "message": "Plain push"})
    second = wait_deploy_of(gitberth, pg.id, pushed["sha"], pg_first["Id"], timeout=240)
    assert second["Trigger"] == "Poll", second

    # ---- Instant deploys: the webhook Gitberth adds on Forgejo and on Bitbucket, and a push through each.
    with domains_turned_on(gitberth, new_page, cloudflare), instant_deploys(gitberth, new_page, w.hook_host):
        fj_host = json.loads(gitberth.db.setting("githosts.list"))[0]["id"]
        fj_hook = f"https://{w.hook_host}/hooks/gitea/{fj_host}"
        until(lambda: any((h.get("config") or {}).get("url") == fj_hook for h in w.forgejo.api("GET", f"repos/{ADMIN}/{fj_name}/hooks")), 90,
              "Gitberth's webhook on the Forgejo repo", seen=lambda: w.forgejo.api("GET", f"repos/{ADMIN}/{fj_name}/hooks"))
        bb_hook = f"https://{w.hook_host}/hooks/bitbucket"
        until(lambda: any(h["url"] == bb_hook and h["secret"] for h in standins.api("GET", f"/bitbucket/repos/{w.bb_user}/{bb_name}")["hooks"]), 90,
              "Gitberth's webhook on the Bitbucket repo", seen=lambda: standins.api("GET", f"/bitbucket/repos/{w.bb_user}/{bb_name}")["hooks"])
        cloudflare.wait_runs()
        # The watcher looks once a minute from its next look on (which the stand-in sees as its git ls-remote of the
        # Bitbucket repo): a deploy that comes before the look after that came from the webhook.
        mark = standins.seq()
        gitberth.save_watch_interval(w.page, SLOW_POLL)
        try:
            quiet_look(standins, f"{w.bb_user}/{bb_name}".lower(), mark)
            before = gitberth.db.last_deployment_id(fj.id)
            sha = w.forgejo.change(fj_name, {"pushed.txt": "a push"}, "Pushed for an instant deploy")
            d = wait_deploy_of(gitberth, fj.id, sha, before, timeout=120)
            assert d["Trigger"] == "Webhook", d
            # (Its delivery was signed with the repo's own webhook secret.) The variable saved from the Environment tab is
            # the app's now too.
            assert gitberth.engine.env(fj.container).get("E2E_SAVED") == "saved from gitberth"

            before = gitberth.db.last_deployment_id(bb.id)
            out = standins.api("POST", f"/bitbucket/repos/{w.bb_user}/{bb_name}/commits", {"files": {"pushed.txt": "a push"}, "message": "Pushed"})
            assert [(x["event"], x["status"]) for x in out["deliveries"]] == [("repo:push", 202)], out["deliveries"]
            d = wait_deploy_of(gitberth, bb.id, out["sha"], before, timeout=120)
            assert d["Trigger"] == "Webhook", d
            # A delivery with a wrong signature is refused, and deploys nothing.
            bad = standins.api("POST", f"/bitbucket/repos/{w.bb_user}/{bb_name}/deliveries", {"event": "repo:push", "signature": "bad"})
            assert bad["status"] == 401, bad
        finally:
            gitberth.save_watch_interval(w.page, 10)
    # The deploy says where it came from.
    gitberth.open(page, f"/apps/{bb.id}/deployments/{d['Id']}")
    meta = page.locator(".gb-hero-meta")
    meta.wait_for()
    assert "Push on Bitbucket" in [flat(t) for t in meta.locator(".gb-tag").all_inner_texts()], meta.inner_text()
    world.fj, world.fj_name, world.bb_app, world.bb_name = fj, fj_name, bb, bb_name


def test_a_forgejo_pull_request_gets_a_preview_with_its_comment_and_statuses(world, page, gitberth):
    w = world
    fj, name = w.fj, w.fj_name
    said = gitberth.set_previews(page, fj, mode="Pull requests")
    assert said.startswith("Saved"), said
    # A pull request pushed for review: Forgejo gives its head as the repo itself, with no branch. It's someone else's
    # code, so with forks off (the default) it gets no preview.
    review = w.forgejo.push_for_review(name, "review-topic", "Pushed for review")
    assert (review["head"]["label"], review["head"]["ref"], review["head"]["repo"]["id"]) == ("", f"refs/pull/{review['number']}/head", review["base"]["repo"]["id"]), review["head"]
    head = w.forgejo.change(name, {"feature.txt": "a feature"}, "A feature", branch="main", new_branch="feature")
    pull = w.forgejo.api("POST", f"repos/{ADMIN}/{name}/pulls", {"head": "feature", "base": "main", "title": "A feature"})
    preview = gitberth.wait_preview(fj.id, pr=pull["number"], timeout=180)
    # The list of pull requests this preview came from had the one pushed for review in it too.
    assert gitberth.preview(fj.id, pr=review["number"]) is None, gitberth.db.previews(fj.id)
    built = wait_deploy_of(gitberth, preview["Id"], head, 0, timeout=300)
    assert built["CommitSha"] == head
    # Gitberth's one comment on the pull request says the preview is ready; the commit has its statuses.
    def comment():
        mine = [c for c in w.forgejo.api("GET", f"repos/{ADMIN}/{name}/issues/{pull['number']}/comments") if c["body"].startswith(MARKER)]
        return mine if len(mine) == 1 and "Ready" in mine[0]["body"] else None
    mine = until(comment, 120, "Gitberth's comment on the pull request to say Ready",
                 seen=lambda: [c["body"][:120] for c in w.forgejo.api("GET", f"repos/{ADMIN}/{name}/issues/{pull['number']}/comments")])
    assert f"Gitberth preview of {fj.name}" in mine[0]["body"], mine[0]["body"]
    statuses = until(lambda: (lambda s: s if any(x["status"] == "success" for x in s) else None)(w.forgejo.api("GET", f"repos/{ADMIN}/{name}/commits/{head}/statuses")),
                     60, "Gitberth's success status on the pull request's commit", seen=lambda: w.forgejo.api("GET", f"repos/{ADMIN}/{name}/commits/{head}/statuses"))
    assert any(s["context"] == f"Gitberth preview: {fj.name}" for s in statuses), statuses
    assert not gitberth.errors(page), gitberth.errors(page)


def test_a_bitbucket_pull_request_from_a_fork_is_previewed_from_the_fork_without_the_apps_secrets(world, page, gitberth, standins):
    w = world
    bb, name = w.bb_app, w.bb_name
    # The app's own variables: a plain one, and one that's secret by its name.
    applied = set_variables(gitberth, page, bb, [{"name": "E2E_PLAIN", "value": "plain value"}, {"name": "E2E_API_TOKEN", "value": "made-up-token"}])
    wait_deployment(gitberth, applied)
    said = gitberth.set_previews(page, bb, mode="Pull requests", forks=True)
    assert said.startswith("Saved"), said
    # Someone's fork, which Gitberth's Bitbucket sign-in can read, and a pull request from a branch of the fork: Bitbucket
    # keeps that branch and its commits in the fork only.
    fork_ws = f"e2e-fork-{secrets.token_hex(2)}"
    fork = f"{fork_ws}/{name}"
    standins.api("POST", "/bitbucket/repos", {"full_name": fork, "members": [fork_ws, w.bb_user], "template": "testapp", "private": True,
                                              "files": {"marker.txt": "from the fork"}})
    head = standins.api("POST", f"/bitbucket/repos/{fork}/commits", {"branch": "patch-1", "files": {"fork.txt": "a fork's change"}, "message": "A fork's change"})["sha"]
    pull = standins.api("POST", f"/bitbucket/repos/{w.bb_user}/{name}/pulls", {"branch": "patch-1", "title": "From a fork", "source": fork})
    assert pull["source"]["repository"]["full_name"] == fork, pull
    preview = gitberth.wait_preview(bb.id, pr=pull["id"], timeout=180)
    assert preview["FromFork"] == 1, preview
    built = wait_deploy_of(gitberth, preview["Id"], head, 0, timeout=300)
    log = gitberth.deploy_log(built["Id"])
    assert f"Fetching {fork} (refs/heads/patch-1), the fork the pull request comes from" in log, log
    assert ("Not given this secret, because the pull request comes from a fork: E2E_API_TOKEN. To give it, turn on Forks' previews get "
            "secrets in the app's Previews settings.") in log, log
    # Its code is the fork's, read with Gitberth's sign-in; it gets the plain variables, the app's and the repo's, and no secret.
    fetched = [c for c in standins.calls(since=0, kind="bitbucket-git", repo=fork.lower()) if c["status"] == 200]
    assert fetched and all(c.get("git_user") == w.bb_user for c in fetched), [(c["path"], c["status"], c.get("git_user")) for c in fetched]
    env = gitberth.engine.env(f"gb-{preview['Slug']}")
    assert (env.get("E2E_PLAIN"), env.get("E2E_FROM_BITBUCKET")) == ("plain value", "from bitbucket"), sorted(env)
    assert "E2E_API_TOKEN" not in env and "E2E_BB_SECURED" not in env, sorted(env)
    # Gitberth's comment on the pull request says Ready; the fork's commit gets no build status (it's the fork's).
    def comment():
        mine = [c for c in standins.api("GET", f"/bitbucket/repos/{w.bb_user}/{name}")["comments"] if c["pr"] == pull["id"]]
        return mine if len(mine) == 1 and "Ready" in mine[0]["content"]["raw"] else None
    until(comment, 120, "Gitberth's comment on the fork's pull request to say Ready",
          seen=lambda: standins.api("GET", f"/bitbucket/repos/{w.bb_user}/{name}")["comments"])
    assert not [s for s in standins.api("GET", f"/bitbucket/repos/{w.bb_user}/{name}")["statuses"] if s["commit"] == head]
    # The Previews tab names the fork, and offers no promote: production builds from its own repo only.
    gitberth.open(page, f"/apps/{bb.key}/previews")
    fork_tag = page.locator(".gb-tag", has_text="Fork").first
    fork_tag.wait_for()
    assert fork_tag.get_attribute("data-tip-detail") == f"Its code comes from {fork}, someone else's copy of the repo"
    assert not gitberth.errors(page), gitberth.errors(page)


def test_a_git_server_over_ssh_deploys_at_once_through_its_own_webhook_and_refuses_a_changed_host_key(world, page, gitberth):
    w = world
    with ssh_git_server(gitberth.engine):
        # ---- Settings › Git hosts: the server by its name, and Gitberth's SSH key, added to the server's git user.
        said = add_host(gitberth, page, "Another Git server", {"#gh-server": SSH_SERVER}, button="Save")
        assert said == "Saved.", said
        section = page.locator(SECTION)
        section.get_by_role("button", name="Make an SSH key").click()
        gitberth.snackbar(page, "^SSH key made")
        public = flat(section.locator("#gh-public-key").inner_text())
        assert public.startswith("ecdsa-sha2-nistp256 "), public
        on_ssh_server("cat >> /home/git/.ssh/authorized_keys", stdin=public + "\n")
        host_id = next(h["id"] for h in json.loads(gitberth.db.setting("githosts.list")) if h["address"] == SSH_SERVER)

        def pinned_keys():
            return next(h for h in json.loads(gitberth.db.setting("githosts.list")) if h["id"] == host_id)["hostKeys"]
        # Its own webhook: the URL on the network (Gitberth's own address) and the post-receive hook that calls it, which
        # goes into the repository on the server as it is.
        script = section.locator("#gh-plain-hook-script pre").inner_text()
        assert re.search(rf"for url in 'http://[^']+/hooks/git/{host_id}/[A-Za-z0-9_-]{{43}}'( 'https://[^']+')?; do", script), script
        name = unique("ssh")
        ssh_repo(f"team/{name}", {**template_files(), "marker.txt": "ssh v1"})
        on_ssh_server(f"cat > /home/git/team/{name}.git/hooks/post-receive && chmod +x /home/git/team/{name}.git/hooks/post-receive", stdin=script,
                      user="git")

        # ---- An app cloned over ssh: the first connection pins the server's host key.
        app = w.made.track(gitberth.create_git_app(w.page, f"git@{SSH_SERVER}:team/{name}.git"))
        gitberth.wait_deploy(app.id, timeout=420)
        assert gitberth.db.app(app.slug)["Owner"] == f"git:git@{SSH_SERVER}:team/{name}.git"
        pinned = pinned_keys()
        assert pinned and all(line.startswith(f"{SSH_SERVER} ") for line in pinned), pinned

        # ---- A push on the server: its hook calls Gitberth, which deploys at once. The watcher looks once a minute from
        # its next look on (an ssh connection the server logs), so a deploy before the look after that came from the hook.
        def looks():
            return gitberth.engine.logs(SSH_SERVER).count("Accepted publickey for git")
        gitberth.save_watch_interval(w.page, SLOW_POLL)
        try:
            seen = looks()
            until(lambda: looks() > seen, 60, "the watcher's next look at the ssh server")
            for _ in range(5):
                now = looks()
                try:
                    stays(lambda: looks() == now, 3, "the watcher to stay away for a minute")
                    break
                except AssertionError:
                    continue
            before = gitberth.db.last_deployment_id(app.id)
            sha = ssh_push(f"team/{name}", {"marker.txt": "ssh v2"}, "Pushed over ssh")
            d = wait_deploy_of(gitberth, app.id, sha, before, timeout=120)
            assert d["Trigger"] == "Webhook", d
        finally:
            gitberth.save_watch_interval(w.page, 10)
        gitberth.open(page, f"/apps/{app.id}/deployments/{d['Id']}")
        meta = page.locator(".gb-hero-meta")
        meta.wait_for()
        assert f"Push on {SSH_SERVER}" in [flat(t) for t in meta.locator(".gb-tag").all_inner_texts()], meta.inner_text()

        # ---- The server's host key changes: Gitberth refuses to connect, and says what to do.
        listening = gitberth.engine.logs(SSH_SERVER).count("Server listening on 0.0.0.0")
        on_ssh_server("rm -f /etc/ssh/ssh_host_* && ssh-keygen -A >/dev/null && kill -HUP 1")
        until(lambda: gitberth.engine.logs(SSH_SERVER).count("Server listening on 0.0.0.0") > listening, 30, "sshd to take its new host keys")
        refused = wait_deployment(gitberth, gitberth.deploy(page, app), ends=("Failed",))
        assert f"{SSH_SERVER}'s SSH host key isn't the one Gitberth pinned the first time, so Gitberth didn't connect." in (refused["Error"] or ""), refused["Error"]

        # ---- Forgotten in Settings › Git hosts: the next connection pins the new key, and the deploy works. (Once one is
        # forgotten, the watcher may pin the new key first: only the keys pinned before are forgotten here.)
        section = open_hosts(gitberth, page)
        section.locator(f".gb-regrow[data-host='{host_id}']").get_by_role("button", name="Change").click()
        forget = section.get_by_role("button", name=f"Forget the host key of {SSH_SERVER}")
        forget.first.wait_for()
        for left in range(len(pinned) - 1, -1, -1):
            forget.first.click()
            gitberth.confirm(page, "Forget")
            gitberth.snackbar(page, "^Forgotten")
            until(lambda: len(set(pinned_keys()) & set(pinned)) <= left, 15, "the pinned key to be forgotten", seen=pinned_keys)
        wait_deployment(gitberth, gitberth.deploy(page, app))
        again = pinned_keys()
        assert again and not set(again) & set(pinned), (pinned, again)
        assert not gitberth.errors(page), gitberth.errors(page)
