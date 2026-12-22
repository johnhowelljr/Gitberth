"""Scenario 62: Vercel KV and Upstash code runs unchanged on an app's Redis (A2); file storage through the AWS SDK (A2b).

The kv app (tests/e2e/apps/kv): a Node server whose code is Vercel KV's and Upstash's own (@vercel/kv 3.0.0 and
@upstash/redis 1.41.1, installed from npm as an app has them). GET /check runs the calls and answers what each gave.

- Deployed from a repo, it gets a Redis from its Settings › Databases. Its deploy without a build gives it REDIS_URL and,
  for the KV stand-in, KV_REST_API_URL, KV_REST_API_TOKEN, KV_REST_API_READ_ONLY_TOKEN, KV_URL, UPSTASH_REDIS_REST_URL and
  UPSTASH_REDIS_REST_TOKEN; gitberth-kv runs from Gitberth's own image, labelled as its helper, on the shared network as
  kv.gitberth.internal, nothing published, nobody's user, a read-only root, with no token anywhere in its settings.
- Through it the app's code sets and gets (JSON values, a counter, a pipeline, a transaction, nil, a hash, a scan), with
  the answers in base64 too (older clients' default); @vercel/kv's kv object pipelines on its own; the read-only token
  reads and its write is refused with NOPERM; a token Gitberth didn't make is Unauthorized. The data is in the Redis.
- The Redis removed with its data, its tokens stop working at once.

Left to the unit tests (KvStandInTests): the protocol's forms (the command in the path, query options, errors and their
status codes), what COMMAND's flags let a read-only token run, the tokens file, and the stand-in's docker run.
"""
import contextlib
import json
import urllib.error
import urllib.request
from types import SimpleNamespace

import pytest

from e2e import config
from e2e.engine import docker
from e2e.net import get
from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique
from test_27_databases import add_database, remove_database

KV_NAMES = ["KV_REST_API_URL", "KV_REST_API_TOKEN", "KV_REST_API_READ_ONLY_TOKEN", "KV_URL", "UPSTASH_REDIS_REST_URL", "UPSTASH_REDIS_REST_TOKEN"]


def get_json(url, timeout=60):
    with urllib.request.urlopen(url, timeout=timeout) as r:
        return json.loads(r.read().decode())


def answer(url):
    try:
        return get_json(url, timeout=10)
    except Exception:  # noqa: BLE001 - not up yet
        return None


@pytest.fixture(scope="module")
def kv_app(gitberth, github, standins):
    with own_apps(gitberth, standins, "kv") as (page, made):
        repo = github.create_repo(unique("kv"), template="kv")
        app = made.track(gitberth.create_git_app(page, repo.url))
        gitberth.wait_deploy(app.id, timeout=480)
        lan = gitberth.lan_url(app.id)
        until(lambda: _up(lan), 60, "the kv app to answer", interval=1)
        yield SimpleNamespace(page=page, app=app, lan=lan)


def _up(lan):
    try:
        with urllib.request.urlopen(lan + "/", timeout=5) as r:
            return r.status == 200
    except Exception:  # noqa: BLE001
        return False


def status_with_token(container, token):
    """What the stand-in answers a PING with this token, asked from inside the app's container (Node's fetch)."""
    script = ("fetch('http://kv.gitberth.internal', {method: 'POST', headers: {authorization: 'Bearer ' + process.env.T}, body: '[\"PING\"]'})"
              ".then(r => console.log(r.status)).catch(e => console.log('error ' + e.message))")
    return docker("exec", "-e", f"T={token}", container, "node", "-e", script, timeout=60).strip()


def test_vercel_kv_and_upstash_code_runs_unchanged_on_the_apps_redis(kv_app, gitberth, engine):
    app, page = kv_app.app, kv_app.page
    before = gitberth.db.last_deployment_id(app.id)
    said = add_database(gitberth, page, app, kind="Redis")
    assert said.startswith(f"Added a Redis, {app.slug}-redis."), said
    gitberth.wait_deploy(app.id, after=before, timeout=300)

    # ---- The variables, from the deploy without a build.
    env = engine.env(app.container)
    assert all(env.get(name) for name in ["REDIS_URL", *KV_NAMES]), {k: bool(env.get(k)) for k in ["REDIS_URL", *KV_NAMES]}
    assert env["KV_REST_API_URL"] == env["UPSTASH_REDIS_REST_URL"] == "http://kv.gitberth.internal"
    assert env["KV_URL"] == env["REDIS_URL"]
    assert env["KV_REST_API_TOKEN"] == env["UPSTASH_REDIS_REST_TOKEN"] != env["KV_REST_API_READ_ONLY_TOKEN"]
    assert env["KV_REST_API_TOKEN"].startswith("gbkv_") and env["KV_REST_API_READ_ONLY_TOKEN"].startswith("gbkvro_")
    log = gitberth.deploy_log(gitberth.db.last_deployment_id(app.id))
    assert "KV_REST_API_TOKEN (Upstash's REST API for its Redis" in log, log[-3000:]
    assert env["KV_REST_API_TOKEN"] not in log and env["KV_REST_API_READ_ONLY_TOKEN"] not in log, "a token is in the deploy log"

    # ---- The stand-in.
    made = engine.wait_running("gitberth-kv", timeout=60)
    assert made["Image"] == engine.inspect(config.GITBERTH_CONTAINER)["Image"], made["Image"]
    labels = made["Config"]["Labels"]
    assert labels.get("gitberth.helper") == "kv", labels
    host = made["HostConfig"]
    assert host["RestartPolicy"]["Name"] == "unless-stopped" and host["ReadonlyRootfs"] and host["CapDrop"] == ["ALL"], host
    assert not host.get("PortBindings"), host.get("PortBindings")
    assert made["Config"]["User"] == "65534:65534", made["Config"]["User"]
    assert "kv.gitberth.internal" in (made["NetworkSettings"]["Networks"]["gitberth"]["Aliases"] or [])
    settings = json.dumps(made)
    assert env["KV_REST_API_TOKEN"] not in settings and env["KV_REST_API_READ_ONLY_TOKEN"] not in settings, "a token is in the stand-in's settings"
    tokens_file = engine.exec(config.GITBERTH_CONTAINER, "cat", "/data/kv/tokens.json")
    assert env["KV_REST_API_TOKEN"] not in tokens_file and env["REDIS_URL"].split(":")[2].split("@")[0] not in tokens_file, "the tokens file holds a secret"

    # ---- The app's own code, through it.
    got = until(lambda: answer(kv_app.lan + "/check"), 60, "the kv app's checks to answer", interval=2, seen=lambda: answer(kv_app.lan + "/check"))
    with open(f"{config.OUT}/kv-check.json", "w", encoding="utf-8") as f:
        json.dump(got, f, ensure_ascii=False, indent=1)
    assert "error" not in got, got.get("error")
    assert got["set"] == "OK" and got["get"] == {"hello": "wörld", "n": 1} and got["ping"] == "PONG", got
    assert got["incr"] == 1, got
    assert got["pipeline"] == ["OK", 2, 2], got["pipeline"]
    assert got["multi"] == ["OK", "x"], got["multi"]
    assert got["nothing"] is None, got
    assert got["base64"] == {"hello": "wörld", "n": 1} and got["base64Ping"] == "PONG", got
    assert got["kv"] == ["from vercel kv", 2, 1], got["kv"]
    assert got["hset"] == 2 and got["hgetall"] == {"a": 1, "b": "two"}, got
    assert got["keys"] == ["gbe2e:a", "gbe2e:b", "gbe2e:counter", "gbe2e:greeting", "gbe2e:h", "gbe2e:kv"], got["keys"]
    assert got["roGet"] == "from vercel kv", got
    assert got["roSet"].startswith("NOPERM this token only reads: it can't run 'set'"), got["roSet"]
    assert got["afterRo"] == "from vercel kv", got
    assert got["wrong"].startswith("Unauthorized"), got["wrong"]
    assert got["env"]["sameToken"] and got["env"]["kvUrlIsRedisUrl"], got["env"]
    # The data is in the app's own Redis.
    redis = f"{app.container}_redis"
    password = env["REDIS_URL"].split(":")[2].split("@")[0]
    assert docker("exec", "-e", f"REDISCLI_AUTH={password}", redis, "redis-cli", "get", "gbe2e:kv").strip() == "from vercel kv"

    # ---- Removed with its data: its tokens stop working.
    token = env["KV_REST_API_TOKEN"]
    assert status_with_token(app.container, token) == "200"
    said = remove_database(gitberth, page, app, f"{app.slug}-redis", delete_data=True)
    assert said.startswith("Deleted"), said
    gitberth.wait_idle(app.id, timeout=300)
    until(lambda: status_with_token(app.container, token) == "401", 30, "the removed Redis's token to stop working",
          seen=lambda: status_with_token(app.container, token))
    assert not any(name in engine.env(app.container) for name in KV_NAMES), engine.env(app.container)
    with open(f"{config.OUT}/kv-standin.log", "w", encoding="utf-8") as f:
        f.write(engine.logs("gitberth-kv"))


# ---- File storage (A2b): an S3 bucket of its own, through the AWS SDK as it's written for AWS ----
#
# The storage app (tests/e2e/apps/storage): @aws-sdk/client-s3 and its presigner, set up from S3_* alone. Deployed from a
# repo, it gets file storage from its Settings › Databases: gitberth-storage is made (the pinned Versity S3 Gateway, its
# files in the volume gitberth-storage-data, published on the LAN), and the app's deploy without a build gives it S3's and
# the AWS SDK's variables. Its code writes, lists and reads a file, uploads one in parts and makes a presigned URL that
# the runner (a browser on the LAN) opens; a bucket that isn't its own is refused to its key. "Anyone can read its files"
# opens a file to anyone without a key (never a list), and off closes it again. Then a save with the app and File storage
# ticked, the app deleted with its data (its bucket goes), and the app picked from the backup: its bucket comes back with
# its files, its key and its public read, and the app reads its file again.
#
# Left to the unit tests (StorageServerTests): the admin commands and their environment, the variables' secrecy, the
# policy's body, the kept buckets, the picked files' filter, and Move in's Vercel Blob.

STORAGE_NAMES = ["S3_ENDPOINT", "S3_REGION", "S3_BUCKET", "S3_ACCESS_KEY_ID", "S3_SECRET_ACCESS_KEY", "AWS_ACCESS_KEY_ID",
                 "AWS_SECRET_ACCESS_KEY", "AWS_REGION", "AWS_ENDPOINT_URL_S3", "S3_FORCE_PATH_STYLE"]
OTHER_BUCKET = "gbe2e-other-files"


@pytest.fixture(scope="module")
def storage_app(gitberth, github, standins):
    with own_apps(gitberth, standins, "storage") as (page, made):
        repo = github.create_repo(unique("files"), template="storage")
        app = made.track(gitberth.create_git_app(page, repo.url))
        gitberth.wait_deploy(app.id, timeout=480)
        lan = gitberth.lan_url(app.id)
        until(lambda: _up(lan), 60, "the storage app to answer", interval=1)
        yield SimpleNamespace(page=page, app=app, lan=lan)


def databases_section(gitberth, page, app):
    # Read afresh: the section reads the app's databases once, when it's drawn (a goto of the same page only scrolls).
    gitberth.open(page, f"/apps/{app.key}/settings")
    page.reload()
    gitberth.wait_ready(page)
    section = page.locator("#sec-databases")
    section.wait_for()
    until(lambda: section.locator(".gb-skel").count() == 0, 30, "the Databases section to load", seen=section.inner_text)
    return section


def anonymous(url):
    """A GET with no key, as anyone on the LAN makes it: (status, text)."""
    try:
        with urllib.request.urlopen(url, timeout=10) as r:
            return r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode(errors="replace")


def flip_public(gitberth, page, app):
    section = databases_section(gitberth, page, app)
    section.get_by_role("switch", name="Anyone can read its files").click()
    return " ".join(gitberth.snackbar(page, r"^(Anyone can read|Only the app|The file storage server)", timeout=60_000).split())


def test_an_apps_file_storage_works_through_the_aws_sdk_with_presigned_urls_public_files_and_a_picked_restore(storage_app, gitberth, engine, tmp_path):
    from test_40_save_restore import delete_with_data, remove_uploaded, restore_picked, save_backup

    app, page = storage_app.app, storage_app.page
    before = gitberth.db.last_deployment_id(app.id)
    section = databases_section(gitberth, page, app)
    section.get_by_role("radio", name="File storage", exact=True).click()
    # File storage asks for no variable: its variables are S3's.
    until(lambda: section.locator("#db-variable").count() == 0, 15, "the variable box to go for file storage", seen=section.inner_text)
    button = section.get_by_role("button", name="Add file storage")
    until(button.is_enabled, 15, "Add file storage to be offered", seen=section.inner_text)
    button.click()
    said = " ".join(gitberth.snackbar(page, r"^Added|didn't|couldn't|can't", timeout=180_000).split())
    bucket = f"{app.slug}-files"
    assert said.startswith(f"Added file storage, the bucket {bucket}."), said
    gitberth.wait_deploy(app.id, after=before, timeout=300)

    # ---- The server: the pinned image, Gitberth's helper, its files in its volume, published on the LAN.
    server = engine.wait_running("gitberth-storage", timeout=60)
    assert server["Config"]["Image"].startswith("versity/versitygw:v1.12.0@sha256:"), server["Config"]["Image"]
    assert server["Config"]["Labels"].get("gitberth.helper") == "storage", server["Config"]["Labels"]
    assert any(m["Type"] == "volume" and m["Name"] == "gitberth-storage-data" and m["Destination"] == "/data" for m in server["Mounts"]), server["Mounts"]
    assert "storage.gitberth.internal" in (server["NetworkSettings"]["Networks"]["gitberth"]["Aliases"] or [])
    assert server["HostConfig"]["CapDrop"] == ["ALL"], server["HostConfig"]["CapDrop"]
    port = server["Config"]["Labels"]["gitberth.storage-port"]
    assert server["HostConfig"]["PortBindings"]["7070/tcp"][0]["HostPort"] == port, server["HostConfig"]["PortBindings"]

    # ---- The variables, from the deploy without a build: S3's and the AWS SDK's, the server's LAN address.
    env = engine.env(app.container)
    assert all(env.get(name) for name in STORAGE_NAMES), {k: bool(env.get(k)) for k in STORAGE_NAMES}
    endpoint = f"http://{config.PUBLIC_HOST}:{port}"
    assert (env["S3_ENDPOINT"], env["AWS_ENDPOINT_URL_S3"], env["S3_BUCKET"], env["S3_FORCE_PATH_STYLE"]) == (endpoint, endpoint, bucket, "true"), env
    assert env["S3_ACCESS_KEY_ID"] == env["AWS_ACCESS_KEY_ID"] and env["S3_SECRET_ACCESS_KEY"] == env["AWS_SECRET_ACCESS_KEY"]
    secret = env["S3_SECRET_ACCESS_KEY"]
    assert secret not in json.dumps(server), "the app's secret key is in the server's settings"
    assert secret not in gitberth.deploy_log(gitberth.db.last_deployment_id(app.id)), "the secret key is in the deploy log"

    # A bucket that isn't the app's (made with the server's own key, as only Gitberth can).
    root = engine.env("gitberth-storage")
    admin = {"ADMIN_ACCESS_KEY_ID": root["ROOT_ACCESS_KEY_ID"], "ADMIN_SECRET_ACCESS_KEY": root["ROOT_SECRET_ACCESS_KEY"], "ADMIN_ENDPOINT_URL": "http://127.0.0.1:7080"}
    engine.exec("gitberth-storage", "versitygw", "admin", "create-bucket", "--owner", root["ROOT_ACCESS_KEY_ID"], "--bucket", OTHER_BUCKET, env=admin)

    # ---- The app's own code: write, list, read, in parts, a presigned URL; another bucket refused.
    got = until(lambda: answer(f"{storage_app.lan}/check?other={OTHER_BUCKET}"), 60, "the storage app's checks to answer", interval=2,
                seen=lambda: answer(f"{storage_app.lan}/check?other={OTHER_BUCKET}"))
    with open(f"{config.OUT}/storage-check.json", "w", encoding="utf-8") as f:
        json.dump(got, f, ensure_ascii=False, indent=1)
    assert "error" not in got, got.get("error")
    assert got["put"] and got["list"] == ["gbe2e/hello.txt", "gbe2e/parts.txt"] and got["get"] == "hello from the app", got
    assert got["contentType"] == "text/plain" and got["parts"] == "in parts", got
    assert got["other"] == "AccessDenied" and got["otherWrite"] == "AccessDenied", got
    assert got["env"] == {"endpoint": endpoint, "sameEndpoint": True, "sameKey": True}, got["env"]
    presigned = got["presigned"]
    assert presigned.startswith(f"{endpoint}/{bucket}/gbe2e/hello.txt?") and "X-Amz-Signature=" in presigned, presigned
    assert anonymous(presigned) == (200, "hello from the app")
    assert anonymous(presigned.replace("X-Amz-Signature=", "X-Amz-Signature=0"))[0] == 403
    # Its row says what the bucket holds.
    section = databases_section(gitberth, page, app)
    until(lambda: "2 files" in section.inner_text(), 30, "the bucket's files on its row", seen=section.inner_text)

    # ---- Anyone can read its files: a file without a key, never a list; off, refused again.
    public = f"{endpoint}/{bucket}/gbe2e/hello.txt"
    assert anonymous(public)[0] == 403
    said = flip_public(gitberth, page, app)
    assert said.startswith(f"Anyone can read its files now, at {endpoint}/{bucket}/"), said
    assert anonymous(public) == (200, "hello from the app")
    assert anonymous(f"{endpoint}/{bucket}/")[0] == 403, "anyone can list the bucket"
    assert flip_public(gitberth, page, app).startswith("Only the app reads its files now")
    assert anonymous(public)[0] == 403
    assert flip_public(gitberth, page, app).startswith("Anyone can read")

    # ---- Saved (the app and File storage), deleted with its data, picked back: its files, key and public read again.
    path = save_backup(gitberth, page, str(tmp_path), {f"app:{app.id}", "gitberth", "volume:gitberth-storage-data"})
    delete_with_data(gitberth, page, app)
    gitberth.wait_app(app.slug, gone=True)
    assert anonymous(public)[0] in (403, 404), "the deleted app's file is still served"
    restore_picked(gitberth, page, path, f"app:{app.id}")
    row = gitberth.wait_app(app.slug, timeout=60)
    lan = gitberth.lan_url(row["Id"])
    until(lambda: get(f"{lan}/file?key=gbe2e/hello.txt") == (200, "hello from the app"), 240, "the restored app to read its file",
          interval=2, seen=lambda: get(f"{lan}/file?key=gbe2e/hello.txt"))
    assert anonymous(public) == (200, "hello from the app"), "its public read didn't come back"
    assert engine.env(row["Container"] or f"gb-{row['Slug']}")["S3_SECRET_ACCESS_KEY"] == secret, "the restored app has another key"
    with contextlib.suppress(Exception):
        remove_uploaded(gitberth, page)
    with open(f"{config.OUT}/storage-server.log", "w", encoding="utf-8") as f:
        f.write(engine.logs("gitberth-storage"))
