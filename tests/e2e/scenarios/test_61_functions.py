"""Scenario 61: a site's api/ functions run as on Vercel (A1).

The functions app (tests/e2e/apps/functions): a static index.html, a package.json with two npm packages (ms and
@vercel/functions) and an api/ folder: hello.js with Vercel's Node helpers (query, a cookie, a JSON body), users/[id].ts
(TypeScript, with a helper in api/_lib bundled in), edge.js (an edge function: Request in, Response out), methods.js (Web
handlers by method), [...slug].js (a CommonJS catch-all), go.js (a redirect), stream.js (a streamed answer), slow.js
(longer than its maxDuration of 2 s in vercel.json), cron.js (vercel.json's cron, every minute), later.js (waitUntil),
throws.js, broken.js (doesn't load) and py/hello.py (Vercel's Python handler class). Its vercel.json has a rewrite to a
function, a single-page fallback rewrite, and a header for /api/*.

- Deployed from a repo, it's a static website with 13 functions: the deploy log lists them and folds Gitberth's own files
  in the Dockerfile; Settings › Build and start says "Functions: 13 from api/ (Node, Python)".
- On its LAN port each function answers as Vercel's would; the fallback never takes a function's address, and a rewrite
  reaches one; a body over 4.5 MB gets 413; a function past its maxDuration gets 504; the source of one that doesn't load
  never shows, and its error and a thrown one's stack are in the container's log.
- The cron job reaches its function on its schedule.

Left to the unit tests (FunctionsTests): which projects get functions, the order of addresses, the nginx config, the
Dockerfile for Node, TypeScript, Python and both, and maxDuration from both places.
"""
import http.client
import json
import subprocess
import time
import urllib.parse
from types import SimpleNamespace

import pytest

from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique


def raw(base, path, method="GET", body=None, headers=None, timeout=20):
    """One request that follows no redirect: (status, headers by lower-case name, body as text)."""
    u = urllib.parse.urlsplit(base)
    conn = http.client.HTTPConnection(u.hostname, u.port, timeout=timeout)
    try:
        conn.request(method, path, body=body, headers=headers or {})
        r = conn.getresponse()
        return r.status, {k.lower(): v for k, v in r.getheaders()}, r.read().decode("utf-8", "replace")
    finally:
        conn.close()


def container_log(name):
    """A container's log as docker logs gives it: what it wrote to stdout and to stderr."""
    r = subprocess.run(["docker", "logs", name], capture_output=True, text=True, timeout=60)
    return r.stdout + r.stderr


def answer(base, path, **kwargs):
    status, headers, body = raw(base, path, **kwargs)
    try:
        return status, headers, json.loads(body)
    except ValueError:
        return status, headers, body


@pytest.fixture(scope="module")
def site(gitberth, github, standins):
    with own_apps(gitberth, standins, "functions") as (page, made):
        repo = github.create_repo(unique("fn"), template="functions")
        app = made.track(gitberth.create_git_app(page, repo.url))
        deploy = gitberth.wait_deploy(app.id, timeout=480)
        lan = gitberth.lan_url(app.id)
        until(lambda: raw(lan, "/api/hello")[0] == 200, 60, "the functions to answer", interval=1, seen=lambda: raw(lan, "/api/hello")[:2])
        yield SimpleNamespace(page=page, app=app, lan=lan, log=gitberth.deploy_log(deploy["Id"]))


def test_the_deploy_says_what_runs_and_settings_shows_it(site, gitberth):
    log = site.log
    assert "Detected Static website" in log, log[-3000:]
    assert "13 functions: " in log and "api/users/[id].ts" in log and "api/py/hello.py" in log, log[-3000:]
    assert "lines of Gitberth's own, the same in every site with functions)" in log, log[-3000:]
    assert gitberth.db.app(site.app.slug)["DetectedFunctions"] == "13 from api/ (Node, Python)"
    gitberth.open(site.page, f"/apps/{site.app.key}/settings")
    note = site.page.locator("[data-tip='app.settings.build-start.functions']")
    note.wait_for(timeout=30_000)
    assert " ".join(note.inner_text().split()) == "Functions: 13 from api/ (Node, Python). They run beside its files, as on Vercel."


def test_node_functions_answer_as_on_vercel(site):
    lan = site.lan
    status, headers, body = answer(lan, "/api/hello?name=gitberth", headers={"Cookie": "flavor=mint"})
    assert status == 200 and body["hello"] == "gitberth" and body["cookie"] == "mint" and body["twoHours"] == 7200000, body
    # vercel.json's header for /api/*, and the function's own.
    assert headers.get("x-fn-test") == "yes" and headers.get("x-own") == "hello", headers
    assert answer(lan, "/api/hello.js")[2]["hello"] == "world"
    status, _, body = answer(lan, "/api/hello", method="POST", body=json.dumps({"a": 1}), headers={"Content-Type": "application/json"})
    assert status == 200 and body["body"] == {"a": 1} and body["method"] == "POST", body
    status, _, body = answer(lan, "/api/users/42")
    assert status == 200 and body == {"id": "42", "greeting": "hi 42", "typescript": True}, body
    status, headers, body = answer(lan, "/api/edge?q=x")
    assert status == 200 and body == {"edge": True, "path": "/api/edge", "q": "x"} and headers.get("set-cookie") == "seen=1; Path=/", (body, headers)
    assert answer(lan, "/api/methods")[2] == {"method": "GET"}
    status, _, body = answer(lan, "/api/methods", method="POST", body=json.dumps({"b": 2}), headers={"Content-Type": "application/json"})
    assert status == 200 and body == {"method": "POST", "got": {"b": 2}}, body
    status, headers, _ = raw(lan, "/api/methods", method="PUT")
    assert status == 405 and headers.get("allow") == "GET, POST", headers
    status, _, body = answer(lan, "/api/a/b/c")
    assert status == 200 and body == {"slug": ["a", "b", "c"]}, body
    status, headers, _ = raw(lan, "/api/go")
    assert (status, headers.get("location")) == (307, "/landing"), (status, headers)


def test_a_streamed_answer_comes_in_pieces(site):
    u = urllib.parse.urlsplit(site.lan)
    conn = http.client.HTTPConnection(u.hostname, u.port, timeout=20)
    try:
        conn.request("GET", "/api/stream")
        r = conn.getresponse()
        assert r.status == 200 and r.getheader("Transfer-Encoding") == "chunked", r.getheaders()
        start = time.monotonic()
        first = r.read1(64)
        took_first = time.monotonic() - start
        rest = r.read()
        took_all = time.monotonic() - start
    finally:
        conn.close()
    assert (first + rest).decode() == "one\ntwo\nthree\n"
    # The first piece comes before the function has finished (it waits 300 ms between pieces).
    assert took_first < 0.5 and took_all > 0.5, (took_first, took_all)


def test_a_python_function_answers(site):
    status, _, body = answer(site.lan, "/api/py/hello?x=1")
    assert status == 200 and body == {"python": True, "path": "/api/py/hello?x=1"}, body


def test_routing_puts_functions_before_the_rewrites(site):
    lan = site.lan
    # The single-page fallback serves index.html for anything else, never a function's address.
    status, _, body = raw(lan, "/some/page")
    assert status == 200 and "functions home" in body, (status, body[:200])
    # A rewrite to a function reaches it; the header for /api/* goes by the address asked for, as on Vercel.
    status, headers, body = answer(lan, "/hello-alias")
    assert status == 200 and body["hello"] == "world" and body["url"] == "/api/hello" and "x-fn-test" not in headers, (body, headers)
    # api/ and package.json aren't served as files: /api/hello.js is the function, package.json the fallback.
    assert "functions home" in raw(lan, "/package.json")[2]


def test_limits_errors_and_waituntil(site):
    lan = site.lan
    status, _, _ = raw(lan, "/api/hello", method="POST", body=b"x" * (5 * 1024 * 1024), headers={"Content-Type": "application/octet-stream"})
    assert status == 413
    start = time.monotonic()
    status, _, body = raw(lan, "/api/slow")
    assert status == 504 and "FUNCTION_INVOCATION_TIMEOUT" in body and 1.5 < time.monotonic() - start < 5, (status, body)
    status, _, body = raw(lan, "/api/throws")
    assert status == 500 and "FUNCTION_INVOCATION_FAILED" in body, (status, body)
    status, _, body = raw(lan, "/api/broken")
    assert status == 500 and "functions-sample-source" not in body and "couldn't load" in body, (status, body)
    assert answer(lan, "/api/later")[2] == {"queued": True}
    until(lambda: answer(lan, "/api/later?check=1")[2] == {"done": True}, 10, "the work given to waitUntil to finish", interval=0.5)
    logs = container_log(site.app.container)
    assert "functions sample: thrown on purpose" in logs and "api/broken.js couldn't load" in logs, logs[-3000:]


def test_the_cron_job_reaches_its_function(site):
    def called():
        calls = answer(site.lan, "/api/cron?peek=1")[2]["calls"]
        return calls if calls else None

    calls = until(called, 130, "vercel.json's cron to call /api/cron", interval=3)
    assert calls[0]["agent"] == "vercel-cron/1.0", calls
