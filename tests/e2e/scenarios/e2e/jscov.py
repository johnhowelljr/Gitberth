"""JS coverage for a coverage run (run.sh --coverage sets E2E_COVERAGE=1; otherwise nothing here does anything).

Every page Gitberth.new_page makes (and each popup it opens) gets Chromium's precise block coverage through a CDP session,
started before its first navigation. It's taken when the page or its context closes, before a navigation to another
origin (whose process would drop it), and at the session's end; each take resets the counts, so the takes add up. Only
Gitberth's own scripts are kept (wwwroot/js: gitberth.js, help.js, tips.js, workbench.js, matched by path), raw, in
$E2E_OUT/jscov/*.json.gz. tests/coverage/jscov.py turns them into Cobertura lines after the run.
"""
import gzip
import json
import os
import re
from urllib.parse import urlsplit

from playwright.sync_api import BrowserContext, Page

from . import config

ON = os.environ.get("E2E_COVERAGE") == "1"
# Gitberth's own scripts; a fingerprinted name (gitberth.<hash>.js, from @Assets) too.
OWN = re.compile(r"/js/(gitberth|help|tips|workbench)(\.[A-Za-z0-9]+)?\.js$")
DIR = os.path.join(config.OUT, "jscov")

_sessions = {}   # id(page) -> (page, its CDP session)
_written = [0]
_notes = []


def _note(text):
    if len(_notes) < 20:
        _notes.append(text)
        print(f"[e2e] JS coverage: {text}")


def _origin(url):
    parts = urlsplit(url or "")
    return (parts.scheme, parts.netloc)


def track(page):
    """Precise coverage on this page from now on (a no-op unless a coverage run, or when it's tracked already)."""
    if not ON or id(page) in _sessions:
        return
    try:
        cdp = page.context.new_cdp_session(page)
        cdp.send("Profiler.enable")
        cdp.send("Profiler.startPreciseCoverage", {"callCount": True, "detailed": True})
    except Exception as e:  # noqa: BLE001 - coverage never fails a scenario
        _note(f"couldn't start on a page: {e}")
        return
    _sessions[id(page)] = (page, cdp)
    page.on("request", lambda request: _before_navigation(page, request))
    page.on("close", lambda _: _sessions.pop(id(page), None))


def _before_navigation(page, request):
    # A main-frame navigation to another origin may move the page to another renderer, whose counts would be lost.
    try:
        if request.is_navigation_request() and request.frame == page.main_frame and _origin(request.url) != _origin(page.url):
            take(page)
    except Exception as e:  # noqa: BLE001
        _note(f"couldn't take it before a navigation: {e}")


def take(page):
    """The page's counts since the last take, for Gitberth's own scripts, into a file of their own."""
    held = _sessions.get(id(page))
    if held is None:
        return
    try:
        result = held[1].send("Profiler.takePreciseCoverage")["result"]
    except Exception:  # noqa: BLE001 - the page or its browser is gone: nothing more to take
        _sessions.pop(id(page), None)
        return
    own = [{"url": s["url"], "functions": s["functions"]} for s in result if OWN.search(urlsplit(s.get("url") or "").path)]
    if not own:
        return
    try:
        os.makedirs(DIR, exist_ok=True)
        _written[0] += 1
        path = os.path.join(DIR, f"{os.getpid()}-{_written[0]:05d}.json.gz")
        with gzip.open(path, "wt", encoding="utf-8") as f:
            json.dump(own, f, separators=(",", ":"))
    except OSError as e:
        _note(f"couldn't write its counts: {e}")


def take_all():
    for page, _ in list(_sessions.values()):
        take(page)


def install():
    """Takes the counts before Page.close and BrowserContext.close, wherever a scenario calls them."""
    if not ON or getattr(Page.close, "_gbe2e_jscov", False):
        return
    page_close, context_close = Page.close, BrowserContext.close

    def close_page(self, *args, **kwargs):
        take(self)
        return page_close(self, *args, **kwargs)

    def close_context(self, *args, **kwargs):
        for page in list(self.pages):
            take(page)
        return context_close(self, *args, **kwargs)

    close_page._gbe2e_jscov = close_context._gbe2e_jscov = True
    Page.close, BrowserContext.close = close_page, close_context
