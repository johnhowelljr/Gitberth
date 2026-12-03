"""The Bitbucket Cloud stand-in (bitbucket.org and api.bitbucket.org), and a plain Git server (git.e2e.test): what
Gitberth's any-Git-host support calls (builder A, scenario 47).

Bitbucket:
- git over smart HTTP at https://bitbucket.org/<workspace>/<slug>.git (git http-backend over bare repos), signed in with
  Basic: a user name and an app password, or x-bitbucket-api-token-auth (or the user name) and an API token. No
  credentials for a private repo is a 401; wrong ones a 401 too.
- The REST API 2.0 at https://api.bitbucket.org/2.0/: /user, /repositories?role=member, a repo's pull requests (open
  ones, one by id), their comments (list, add, edit), build statuses on a commit, and the repo's webhooks (list, add,
  change, delete; each with a UUID, and a secret it signs deliveries with). Answers are one page (no "next"). Basic
  auth: the user name or the account's email, and the app password or API token.
- A push or a pull request through the control API sends Bitbucket's delivery (repo:push, pullrequest:created) to each
  webhook that asked for it, signed X-Hub-Signature: sha256=<hex> with its secret, through Cloudflare's edge as GitHub's
  deliveries go.
- A pull request from a fork (another repo here, named as its source) has its branch and commits in the fork only, as on
  Bitbucket: the repo the pull request is for has no ref of it.
- A repo's repository variables (Pipelines: /pipelines_config/variables, list, add, change and delete by UUID), for its
  members only; a secured one is listed without its value, as Bitbucket never gives it out.

The plain Git server answers git's smart HTTP at https://git.e2e.test/<path>.git, Basic auth with the user and password
a scenario set (none: anyone). Every call is recorded: kinds bitbucket, bitbucket-git and plaingit."""
import base64
import hashlib
import hmac
import json
import os
import re
import shutil
import subprocess
import tempfile
import threading
import time
import urllib.parse
import uuid
from concurrent.futures import ThreadPoolExecutor

from common import ApiError, Response, iso, log, log_exception
from gh import describe_git_request, git

BB_HOSTS = ("bitbucket.org", "api.bitbucket.org")
PLAIN_HOSTS = ("git.e2e.test",)
API_ROOT = "/2.0/"
GIT_PATH = re.compile(r"^/(?P<path>.+?)(?:\.git)?(?P<rest>/(?:info/refs|git-upload-pack|git-receive-pack|HEAD|objects/.*))$")
# Bitbucket's webhook senders, as Atlassian lists them (a documentation-like range here).
HOOK_SENDER = "104.192.142.{}"
DELIVERY_TIMEOUT = 10


def _basic(headers):
    """(user, secret) from a Basic Authorization header, or None."""
    auth = headers.get("Authorization") or ""
    scheme, _, cred = auth.strip().partition(" ")
    if scheme.lower() != "basic":
        return None
    try:
        user, _, secret = base64.b64decode(cred.strip()).decode("utf-8", "replace").partition(":")
    except ValueError:
        return None
    return user, secret


def git_http_backend(root, rel, rest, req):
    """git http-backend over the bare repo <root>/<rel>, as gh.py serves GitHub's."""
    env = {
        "GIT_PROJECT_ROOT": root, "GIT_HTTP_EXPORT_ALL": "1", "PATH_INFO": "/" + rel + rest, "REQUEST_METHOD": req.method,
        "QUERY_STRING": req.query_string, "CONTENT_TYPE": req.headers.get("Content-Type") or "", "CONTENT_LENGTH": str(len(req.body)),
        "REMOTE_ADDR": req.client, "PATH": os.environ.get("PATH", "/usr/bin:/bin"), "HOME": os.environ.get("HOME", "/root"),
    }
    if req.headers.get("Git-Protocol"):
        env["HTTP_GIT_PROTOCOL"] = req.headers["Git-Protocol"]
    if req.headers.get("Content-Encoding"):
        env["HTTP_CONTENT_ENCODING"] = req.headers["Content-Encoding"]
    p = subprocess.run(["git", "http-backend"], input=req.body, env=env, capture_output=True, timeout=120)
    head, sep, body = p.stdout.partition(b"\r\n\r\n")
    if not sep:
        head, sep, body = p.stdout.partition(b"\n\n")
    if not sep:
        return Response.text(500, "git http-backend: " + p.stderr.decode("utf-8", "replace"))
    status, headers = 200, {}
    for line in head.decode("latin-1").splitlines():
        k, _, v = line.partition(":")
        if k.strip().lower() == "status":
            status = int(v.strip().split()[0])
        elif k.strip():
            headers[k.strip()] = v.strip()
    return Response(status, body, headers)


def commit_files(path, branch, files, message):
    """Commits the files (None deletes one) on top of the branch (a new branch starts from the default one), and moves
    the branch there. Returns (sha, before)."""
    def sha_of(ref):
        r = subprocess.run(["git", "--git-dir", path, "rev-parse", "--verify", "--quiet", f"refs/heads/{ref}"], capture_output=True, text=True)
        return r.stdout.strip() or None
    before = sha_of(branch)
    head = subprocess.run(["git", "--git-dir", path, "symbolic-ref", "--short", "HEAD"], capture_output=True, text=True).stdout.strip() or "main"
    start = before or sha_of(head)
    with tempfile.TemporaryDirectory(prefix="gbe2e-bb-") as work:
        git("init", "-q", work)
        if start:
            git("fetch", "-q", "--no-tags", path, start, cwd=work)
            git("checkout", "-q", "--detach", "FETCH_HEAD", cwd=work)
        for rel, content in (files or {}).items():
            target = os.path.join(work, rel)
            if content is None:
                if os.path.isdir(target):
                    shutil.rmtree(target)
                elif os.path.exists(target):
                    os.remove(target)
                continue
            os.makedirs(os.path.dirname(target) or work, exist_ok=True)
            with open(target, "wb") as f:
                f.write(content if isinstance(content, (bytes, bytearray)) else str(content).encode())
        git("add", "-A", cwd=work)
        git("commit", "-q", "--allow-empty", "-m", message, cwd=work)
        sha = git("rev-parse", "HEAD", cwd=work).strip()
        git("push", "-q", "--force", path, f"HEAD:refs/heads/{branch}", cwd=work)
    return sha, before


def template_files(templates, template):
    root = os.path.join(templates, template)
    if not os.path.isdir(root):
        raise ApiError(404, f"No app template '{template}'")
    out = {}
    for d, _, names in os.walk(root):
        for n in names:
            full = os.path.join(d, n)
            with open(full, "rb") as f:
                out[os.path.relpath(full, root).replace(os.sep, "/")] = f.read()
    return out


class Bitbucket:
    HOSTS = BB_HOSTS

    def __init__(self, root, templates, recorder, edge=None):
        self.root = root
        self.templates = templates
        self.rec = recorder
        self.edge = edge
        self.lock = threading.RLock()
        self.pool = ThreadPoolExecutor(max_workers=4, thread_name_prefix="bb-delivery")
        self.reset()

    def reset(self):
        with self.lock:
            shutil.rmtree(self.root, ignore_errors=True)
            os.makedirs(self.root, exist_ok=True)
            self.users = {}      # username -> {"email", "secrets": {secret: kind}}
            self.repos = {}      # "ws/slug" lower -> repo dict
            self.deliveries = []
            self.next_id = 1

    def _id(self):
        self.next_id += 1
        return self.next_id

    # ---- who's calling ----

    def user_of(self, req, for_git=False):
        """The user the Basic credentials are, or None (no credentials); ApiError 401 for wrong ones."""
        cred = _basic(req.headers)
        if cred is None:
            return None
        name, secret = cred
        for username, u in self.users.items():
            kind = u["secrets"].get(secret)
            if kind is None:
                continue
            if name == username or name == u["email"] or (for_git and name == "x-bitbucket-api-token-auth" and kind == "api_token"):
                return username
        raise ApiError(401, "Unauthorized")

    def kind_of(self, req):
        return "bitbucket" if req.host == "api.bitbucket.org" else "bitbucket-git"

    def describe(self, req, call):
        if call["kind"] == "bitbucket-git":
            m = GIT_PATH.match(req.path)
            if m:
                call["repo"] = m["path"].lower()
                call["git"] = describe_git_request(m["rest"], req)
        else:
            m = re.match(r"^/2\.0/repositories/(?P<ws>[^/]+)/(?P<slug>[^/]+)", req.path)
            if m:
                call["repo"] = f"{urllib.parse.unquote(m['ws'])}/{urllib.parse.unquote(m['slug'])}".lower()

    def repo(self, full_name):
        r = self.repos.get(full_name.lower())
        if r is None:
            raise ApiError(404, f"No repository {full_name}")
        return r

    def sees(self, user, r):
        return not r["private"] or (user is not None and user in r["members"])

    # ---- git ----

    def git_http(self, req, call):
        m = GIT_PATH.match(req.path)
        if not m:
            return Response.text(404, "Not Found")
        call["repo"] = m["path"].lower()
        try:
            user = self.user_of(req, for_git=True)
        except ApiError:
            return Response.text(401, "Invalid credentials\n", {"WWW-Authenticate": 'Basic realm="Bitbucket.org HTTP"'})
        r = self.repos.get(m["path"].lower())
        if r is None or not self.sees(user, r):
            if user is None:
                return Response.text(401, "", {"WWW-Authenticate": 'Basic realm="Bitbucket.org HTTP"'})
            return Response.text(404, "Repository not found\n")
        if m["rest"].endswith("git-receive-pack") or req.query.get("service") == "git-receive-pack":
            return Response.text(403, "The rig takes pushes through its control API.\n")
        call["git_user"] = user
        return git_http_backend(os.path.dirname(r["path"]), os.path.basename(r["path"]), m["rest"], req)

    # ---- the REST API ----

    def api(self, req, call):
        path = req.path
        if not path.startswith(API_ROOT):
            return self.error(404, "Resource not found")
        rest = path[len(API_ROOT):]
        try:
            user = self.user_of(req)
            call["bb_user"] = user
            with self.lock:
                return self.route(req, rest, user)
        except ApiError as e:
            return self.error(e.status, e.message)

    @staticmethod
    def error(status, message):
        return Response.json(status, {"type": "error", "error": {"message": message}})

    @staticmethod
    def page(values):
        return Response.json(200, {"pagelen": 50, "size": len(values), "page": 1, "values": values})

    def route(self, req, rest, user):
        m = None
        if rest == "user" and req.method == "GET":
            if user is None:
                raise ApiError(401, "Unauthorized")
            return Response.json(200, {"username": user, "display_name": user, "account_id": f"acc-{user}", "type": "user"})
        if rest == "repositories" and req.method == "GET":
            if user is None:
                raise ApiError(401, "Unauthorized")
            return self.page([self.repo_json(r) for r in self.repos.values() if user in r["members"]])
        m = re.match(r"^repositories/(?P<ws>[^/]+)/(?P<slug>[^/]+)(?P<rest>/.*)?$", rest)
        if not m:
            raise ApiError(404, "Resource not found")
        r = self.repos.get(f"{urllib.parse.unquote(m['ws'])}/{urllib.parse.unquote(m['slug'])}".lower())
        if r is None or not self.sees(user, r):
            raise ApiError(404, "Repository not found")
        sub = m["rest"] or ""
        write = req.method != "GET"
        if write and (user is None or user not in r["members"]):
            raise ApiError(403 if user else 401, "You don't have access to this repository")
        if sub == "/pullrequests" and req.method == "GET":
            state = (req.query.get("state") or "OPEN").upper()
            return self.page([self.pr_json(r, p) for p in sorted(r["prs"].values(), key=lambda p: p["id"]) if p["state"] == state])
        pm = re.match(r"^/pullrequests/(?P<id>\d+)(?P<rest>/.*)?$", sub)
        if pm:
            pr = r["prs"].get(int(pm["id"]))
            if pr is None:
                raise ApiError(404, "Pull request not found")
            prest = pm["rest"] or ""
            if prest == "" and req.method == "GET":
                return Response.json(200, self.pr_json(r, pr))
            if prest == "/comments" and req.method == "GET":
                return self.page([self.comment_json(r, c) for c in r["comments"].values() if c["pr"] == pr["id"]])
            if prest == "/comments" and req.method == "POST":
                raw = ((req.json({}) or {}).get("content") or {}).get("raw")
                if not raw:
                    raise ApiError(400, "content.raw is required")
                c = {"id": self._id(), "pr": pr["id"], "raw": raw, "user": user, "edits": 0, "deleted": False}
                r["comments"][c["id"]] = c
                return Response.json(201, self.comment_json(r, c))
            cm = re.match(r"^/comments/(?P<cid>\d+)$", prest)
            if cm and req.method == "PUT":
                c = r["comments"].get(int(cm["cid"]))
                if c is None or c["pr"] != pr["id"] or c["deleted"]:
                    raise ApiError(404, "Comment not found")
                c["raw"] = ((req.json({}) or {}).get("content") or {}).get("raw") or c["raw"]
                c["edits"] += 1
                return Response.json(200, self.comment_json(r, c))
            raise ApiError(404, "Resource not found")
        sm = re.match(r"^/commit/(?P<sha>[0-9a-f]{7,40})/statuses/build$", sub)
        if sm and req.method == "POST":
            b = req.json({}) or {}
            for k in ("key", "state", "url"):
                if not b.get(k):
                    raise ApiError(400, f"{k} is required")
            if b["state"] not in ("INPROGRESS", "SUCCESSFUL", "FAILED", "STOPPED"):
                raise ApiError(400, "state is invalid")
            if len(b["key"]) > 40:
                raise ApiError(400, "key is too long")
            s = dict(b, commit=sm["sha"], user=user, at=iso())
            r["statuses"].append(s)
            return Response.json(201, s)
        if sub.startswith("/pipelines_config/variables"):
            return self.variables(req, r, sub, user)
        if sub == "/hooks" and req.method == "GET":
            return self.page([self.hook_json(h) for h in r["hooks"].values()])
        if sub == "/hooks" and req.method == "POST":
            b = req.json({}) or {}
            if not b.get("url") or not b.get("events"):
                raise ApiError(400, "url and events are required")
            h = {"uuid": "{" + str(uuid.uuid4()) + "}", "url": b["url"], "active": bool(b.get("active", True)), "events": list(b["events"]),
                 "description": b.get("description") or "", "secret": b.get("secret"), "made_by": "api"}
            r["hooks"][h["uuid"]] = h
            return Response.json(201, self.hook_json(h))
        hm = re.match(r"^/hooks/(?P<uuid>[^/]+)$", sub)
        if hm:
            key = urllib.parse.unquote(hm["uuid"])
            h = r["hooks"].get(key)
            if h is None:
                raise ApiError(404, "Webhook not found")
            if req.method == "PUT":
                b = req.json({}) or {}
                for k in ("url", "active", "events", "description", "secret"):
                    if k in b:
                        h[k] = b[k]
                return Response.json(200, self.hook_json(h))
            if req.method == "DELETE":
                del r["hooks"][key]
                return Response(204)
        raise ApiError(404, "Resource not found")

    KEY = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")

    def variables(self, req, r, sub, user):
        """The repo's repository variables, as Pipelines keeps them: its members' only."""
        if user is None or user not in r["members"]:
            raise ApiError(403 if user else 401, "You don't have access to this repository's variables")
        if sub == "/pipelines_config/variables" and req.method == "GET":
            return self.page([self.variable_json(v) for v in r["variables"].values()])
        if sub == "/pipelines_config/variables" and req.method == "POST":
            b = req.json({}) or {}
            key = b.get("key") or ""
            if not self.KEY.match(key) or key.upper().startswith("BITBUCKET_"):
                raise ApiError(400, f"Invalid variable key: {key}")
            if any(v["key"] == key for v in r["variables"].values()):
                raise ApiError(409, f"A variable with the key {key} exists already")
            v = {"uuid": "{" + str(uuid.uuid4()) + "}", "key": key, "value": str(b.get("value") or ""), "secured": bool(b.get("secured"))}
            r["variables"][v["uuid"]] = v
            return Response.json(201, self.variable_json(v))
        vm = re.match(r"^/pipelines_config/variables/(?P<uuid>[^/]+)$", sub)
        if vm:
            v = r["variables"].get(urllib.parse.unquote(vm["uuid"]))
            if v is None:
                raise ApiError(404, "Variable not found")
            if req.method == "PUT":
                b = req.json({}) or {}
                v["value"] = str(b.get("value", v["value"]))
                v["secured"] = bool(b.get("secured", v["secured"]))
                return Response.json(200, self.variable_json(v))
            if req.method == "DELETE":
                del r["variables"][v["uuid"]]
                return Response(204)
        raise ApiError(404, "Resource not found")

    @staticmethod
    def variable_json(v):
        out = {"type": "pipeline_variable", "uuid": v["uuid"], "key": v["key"], "secured": v["secured"]}
        if not v["secured"]:
            out["value"] = v["value"]
        return out

    def repo_json(self, r):
        return {"type": "repository", "full_name": r["full_name"], "name": r["slug"], "slug": r["slug"], "is_private": r["private"],
                "description": "", "mainbranch": {"name": r["default_branch"]},
                "links": {"html": {"href": f"https://bitbucket.org/{r['full_name']}"},
                          "clone": [{"name": "https", "href": f"https://bitbucket.org/{r['full_name']}.git"}]}}

    def pr_json(self, r, p):
        source_repo = p.get("source_repo") or r["full_name"]
        return {"type": "pullrequest", "id": p["id"], "title": p["title"], "state": p["state"],
                "source": {"branch": {"name": p["branch"]}, "commit": {"hash": p["sha"][:12]}, "repository": {"full_name": source_repo}},
                "destination": {"branch": {"name": r["default_branch"]}, "repository": {"full_name": r["full_name"]}},
                "links": {"html": {"href": f"https://bitbucket.org/{r['full_name']}/pull-requests/{p['id']}"}}}

    @staticmethod
    def comment_json(r, c):
        return {"type": "pullrequest_comment", "id": c["id"], "content": {"raw": c["raw"]}, "deleted": c["deleted"], "user": {"username": c["user"]}}

    @staticmethod
    def hook_json(h):
        # Bitbucket never shows a webhook's secret back, only that it has one.
        return {"type": "webhook_subscription", "uuid": h["uuid"], "url": h["url"], "active": h["active"], "events": h["events"],
                "description": h["description"], "secret_set": bool(h.get("secret"))}

    # ---- what people do on Bitbucket (the control API's actions) ----

    def add_user(self, username, email=None):
        with self.lock:
            u = self.users.setdefault(username, {"email": email or f"{username}@example.com", "secrets": {}})
            return u

    def add_secret(self, username, kind="app_password", email=None):
        with self.lock:
            u = self.add_user(username, email)
            secret = ("ATBB" if kind == "app_password" else "ATATT") + base64.b32encode(os.urandom(15)).decode().rstrip("=").lower()
            u["secrets"][secret] = kind
            return secret

    def create_repo(self, full_name, members, files=None, template=None, private=True, branch="main"):
        with self.lock:
            key = full_name.lower()
            if key in self.repos:
                raise ApiError(409, f"{full_name} exists already")
            ws, slug = full_name.split("/", 1)
            path = os.path.join(self.root, ws.lower(), slug.lower() + ".git")
            os.makedirs(os.path.dirname(path), exist_ok=True)
            git("init", "--bare", "-q", "-b", branch, path)
            r = {"full_name": full_name, "slug": slug, "path": path, "private": bool(private), "default_branch": branch, "members": set(members),
                 "hooks": {}, "prs": {}, "comments": {}, "statuses": [], "variables": {}}
            self.repos[key] = r
            content = template_files(self.templates, template) if template else {}
            content.update(files or {})
            commit_files(path, branch, content, "Initial commit")
            return r

    def branch_sha(self, r, branch):
        out = subprocess.run(["git", "--git-dir", r["path"], "rev-parse", "--verify", "--quiet", f"refs/heads/{branch}"], capture_output=True, text=True)
        return out.stdout.strip() or None

    def commit(self, r, branch, files, message, user="e2e-bot"):
        with self.lock:
            sha, before = commit_files(r["path"], branch, files, message)
            jobs = self._emit(r, "repo:push", {
                "push": {"changes": [{"new": {"type": "branch", "name": branch, "target": {"hash": sha}},
                                      "old": {"type": "branch", "name": branch, "target": {"hash": before}} if before else None}]},
                "repository": self.repo_json(r), "actor": {"username": user}})
            # A pull request from this branch moves on with it: this repo's own, and any repo's from this one as a fork.
            for target in self.repos.values():
                for p in target["prs"].values():
                    source = (p.get("source_repo") or target["full_name"]).lower()
                    if source == r["full_name"].lower() and p["branch"] == branch and p["state"] == "OPEN":
                        p["sha"] = sha
                        jobs += self._emit(target, "pullrequest:updated",
                                           {"pullrequest": self.pr_json(target, p), "repository": self.repo_json(target), "actor": {"username": user}})
            return {"sha": sha, "before": before, "branch": branch}, jobs

    def open_pull(self, r, branch, title, user="e2e-bot", source=None):
        """A pull request into r's default branch from its branch, or (source: a fork's full name) from the fork's branch."""
        with self.lock:
            fork = self.repo(source) if source else None
            sha = self.branch_sha(fork or r, branch)
            if sha is None:
                raise ApiError(400, f"No branch {branch}" + (f" in {source}" if source else ""))
            p = {"id": len(r["prs"]) + 1, "title": title, "branch": branch, "sha": sha, "state": "OPEN"}
            if fork is not None:
                p["source_repo"] = fork["full_name"]
            r["prs"][p["id"]] = p
            jobs = self._emit(r, "pullrequest:created", {"pullrequest": self.pr_json(r, p), "repository": self.repo_json(r), "actor": {"username": user}})
            return self.pr_json(r, p), jobs

    def _emit(self, r, event, payload):
        return [self.pool.submit(self._safe_deliver, r, h, event, payload) for h in list(r["hooks"].values()) if h["active"] and event in h["events"]]

    def _safe_deliver(self, r, h, event, payload):
        try:
            return self.deliver(r, h, event, payload)
        except Exception:  # noqa: BLE001
            log_exception("bitbucket delivery")
            return None

    def deliver(self, r, h, event, payload, signature=None, via_tunnel=True):
        """One delivery, as Bitbucket sends it, through Cloudflare's edge to wherever the webhook's URL leads; signed with the
        webhook's secret (X-Hub-Signature: sha256=<hex>) unless signature says otherwise ("none", "bad")."""
        body = json.dumps(payload, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
        headers = {"Content-Type": "application/json", "User-Agent": "Bitbucket-Webhooks/2.0", "X-Event-Key": event,
                   "X-Request-UUID": str(uuid.uuid4()), "X-Hook-UUID": h["uuid"] if h else "", "X-Attempt-Number": "1"}
        secret = (h or {}).get("secret")
        if signature == "bad":
            secret = "not-the-secret"
        if secret and signature != "none":
            headers["X-Hub-Signature"] = "sha256=" + hmac.new(secret.encode(), body, hashlib.sha256).hexdigest()
        url = (h or {}).get("url") or ""
        sender = HOOK_SENDER.format(1 + int(time.time()) % 200)
        record = {"seq": self.rec.next_seq(), "at": time.time(), "repo": r["full_name"].lower(), "event": event, "url": url, "headers": headers,
                  "payload": payload, "status": None, "error": None, "route": None, "response_body": None, "hook": (h or {}).get("uuid")}
        if via_tunnel and self.edge is not None:
            result = self.edge(url, "POST", headers, body, client_ip=sender, verify_tls=True, timeout=DELIVERY_TIMEOUT)
            record.update(status=result["status"], error=result["error"], route=result["route"], response_body=(result.get("body") or "")[:2000])
        with self.lock:
            self.deliveries.append(record)
        log(f"bitbucket delivery {event} for {record['repo']} to {urllib.parse.urlsplit(url).hostname}: {record['status'] or record['error']}")
        return record

    def state(self, r):
        return {"full_name": r["full_name"], "private": r["private"], "default_branch": r["default_branch"],
                "branches": {b.split(" ", 1)[1]: b.split(" ", 1)[0] for b in git("--git-dir", r["path"], "for-each-ref", "--format=%(objectname) %(refname:short)",
                                                                                   "refs/heads/").splitlines() if " " in b},
                "hooks": [dict(self.hook_json(h), secret=h.get("secret"), made_by=h.get("made_by")) for h in r["hooks"].values()],
                "prs": [self.pr_json(r, p) for p in r["prs"].values()],
                "comments": [dict(self.comment_json(r, c), pr=c["pr"], edits=c["edits"]) for c in r["comments"].values()],
                "statuses": list(r["statuses"]),
                "variables": [dict(v) for v in r["variables"].values()]}


class PlainGit:
    """A plain Git server: bare repos over smart HTTP, with one user and password per repo (or none)."""
    HOSTS = PLAIN_HOSTS

    def __init__(self, root, templates, recorder):
        self.root = root
        self.templates = templates
        self.rec = recorder
        self.lock = threading.RLock()
        self.reset()

    def reset(self):
        with self.lock:
            shutil.rmtree(self.root, ignore_errors=True)
            os.makedirs(self.root, exist_ok=True)
            self.repos = {}  # path (without .git) -> {"path", "user", "password"}

    def describe(self, req, call):
        m = GIT_PATH.match(req.path)
        if m:
            call["repo"] = m["path"].lower()
            call["git"] = describe_git_request(m["rest"], req)

    def git_http(self, req, call):
        m = GIT_PATH.match(req.path)
        if not m:
            call["unrouted"] = True
            return Response.text(404, "Not Found")
        r = self.repos.get(m["path"].lower())
        if r is None:
            return Response.text(404, "Repository not found\n")
        if r["user"]:
            cred = _basic(req.headers)
            if cred != (r["user"], r["password"]):
                return Response.text(401, "", {"WWW-Authenticate": 'Basic realm="git.e2e.test"'})
            call["git_user"] = r["user"]
        if m["rest"].endswith("git-receive-pack") or req.query.get("service") == "git-receive-pack":
            return Response.text(403, "The rig takes pushes through its control API.\n")
        return git_http_backend(self.root, os.path.relpath(r["path"], self.root).replace(os.sep, "/"), m["rest"], req)

    def create_repo(self, path, files=None, template=None, user=None, password=None, branch="main"):
        with self.lock:
            key = path.strip("/").lower()
            if key in self.repos:
                raise ApiError(409, f"{path} exists already")
            full = os.path.join(self.root, key + ".git")
            os.makedirs(os.path.dirname(full), exist_ok=True)
            git("init", "--bare", "-q", "-b", branch, full)
            content = template_files(self.templates, template) if template else {}
            content.update(files or {})
            commit_files(full, branch, content, "Initial commit")
            self.repos[key] = {"path": full, "user": user, "password": password}
            return {"path": key, "url": f"https://git.e2e.test/{key}.git"}

    def commit(self, path, branch, files, message):
        with self.lock:
            r = self.repos.get(path.strip("/").lower())
            if r is None:
                raise ApiError(404, f"No repository {path}")
            sha, before = commit_files(r["path"], branch, files, message)
            return {"sha": sha, "before": before, "branch": branch}


def control_routes(bb, plain):
    """The control API's routes: /__control/bitbucket/... and /__control/plaingit/..."""
    routes = []

    def route(method, pattern):
        def add(fn):
            routes.append((method, re.compile("^/__control" + pattern + "$"), fn))
            return fn
        return add

    def body(req):
        return req.json({}) or {}

    def wait(jobs, req):
        if req.query.get("wait") in ("0", "false") or not jobs:
            return []
        out = []
        for j in jobs:
            try:
                d = j.result(timeout=30)
            except Exception:  # noqa: BLE001
                d = None
            if d is not None:
                out.append({"event": d["event"], "status": d["status"], "error": d["error"], "seq": d["seq"]})
        return out

    def files_of(b):
        return {k: (base64.b64decode(v["b64"]) if isinstance(v, dict) and "b64" in v else v) for k, v in (b.get("files") or {}).items()}

    @route("POST", "/bitbucket/tokens")
    def c_token(req):
        """{username, email, kind: app_password or api_token}"""
        b = body(req)
        secret = bb.add_secret(b["username"], b.get("kind") or "app_password", b.get("email"))
        return {"secret": secret, "username": b["username"], "email": bb.users[b["username"]]["email"]}

    @route("POST", "/bitbucket/repos")
    def c_repo(req):
        """{full_name: workspace/slug, members: [usernames], files, template, private}"""
        b = body(req)
        r = bb.create_repo(b["full_name"], b.get("members") or [], files_of(b), b.get("template"), b.get("private", True))
        return bb.state(r)

    @route("GET", "/bitbucket/repos/(?P<ws>[^/]+)/(?P<slug>[^/]+)")
    def c_state(req, ws, slug):
        with bb.lock:
            return bb.state(bb.repo(f"{ws}/{slug}"))

    @route("POST", "/bitbucket/repos/(?P<ws>[^/]+)/(?P<slug>[^/]+)/commits")
    def c_commit(req, ws, slug):
        """{branch, files, message}"""
        b = body(req)
        out, jobs = bb.commit(bb.repo(f"{ws}/{slug}"), b.get("branch") or "main", files_of(b), b.get("message") or "A commit")
        return dict(out, deliveries=wait(jobs, req))

    @route("POST", "/bitbucket/repos/(?P<ws>[^/]+)/(?P<slug>[^/]+)/pulls")
    def c_pull(req, ws, slug):
        """{branch, title, source}: source is a fork's full name, for a pull request from the fork's branch."""
        b = body(req)
        out, jobs = bb.open_pull(bb.repo(f"{ws}/{slug}"), b["branch"], b.get("title") or b["branch"], source=b.get("source"))
        return dict(out, deliveries=wait(jobs, req))

    @route("POST", "/bitbucket/repos/(?P<ws>[^/]+)/(?P<slug>[^/]+)/variables")
    def c_variable(req, ws, slug):
        """{key, value, secured}: a repository variable, as someone set it in Bitbucket."""
        b = body(req)
        with bb.lock:
            r = bb.repo(f"{ws}/{slug}")
            v = {"uuid": "{" + str(uuid.uuid4()) + "}", "key": b["key"], "value": str(b.get("value") or ""), "secured": bool(b.get("secured"))}
            r["variables"][v["uuid"]] = v
            return bb.variable_json(v)

    @route("POST", "/bitbucket/repos/(?P<ws>[^/]+)/(?P<slug>[^/]+)/deliveries")
    def c_send(req, ws, slug):
        """{event, signature: none or bad, via_tunnel}: one delivery through the newest webhook Gitberth made."""
        b = body(req)
        r = bb.repo(f"{ws}/{slug}")
        hooks = [h for h in r["hooks"].values() if h.get("made_by") == "api"]
        if not hooks:
            raise ApiError(404, "No webhook made through the API")
        return bb.deliver(r, hooks[-1], b.get("event") or "repo:push", {"repository": bb.repo_json(r), "actor": {"username": "e2e-bot"}},
                          signature=b.get("signature"), via_tunnel=b.get("via_tunnel", True))

    @route("GET", "/bitbucket/deliveries")
    def c_deliveries(req):
        since = int(req.query.get("since") or 0)
        with bb.lock:
            return {"deliveries": [d for d in bb.deliveries if d["seq"] > since]}

    @route("POST", "/plaingit/repos")
    def c_plain_repo(req):
        """{path, files, template, user, password}"""
        b = body(req)
        return plain.create_repo(b["path"], files_of(b), b.get("template"), b.get("user"), b.get("password"))

    @route("POST", "/plaingit/commits")
    def c_plain_commit(req):
        """{path, branch, files, message}"""
        b = body(req)
        return plain.commit(b["path"], b.get("branch") or "main", files_of(b), b.get("message") or "A commit")

    return routes
