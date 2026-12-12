"""Scenario 52: builds and images as Docker has them, on any engine (Engines, M5b). On Podman, which has no BuildKit of its
own, image builds run in buildx's builder (buildx_buildkit_default): Gitberth joins it to its network, hands it a base
image only this host has, shows and clears its cache in Settings › Disk, and keeps it out of Apps. On Docker the same
tests hold, with BuildKit's own.

One Git app serves the tests, in this order:
- Its Dockerfile starts FROM gbe2e/local-base:<n>, a tag made on the rig's engine (of the rig's python image), in no
  registry, and a RUN step looks up gitberth (Gitberth's own container) by name and keeps the address it found. It
  deploys, answers on its LAN address with that address (Gitberth's own on its network) and its marker, its deploy log
  says the build reached the containers by name, and, on Podman, that the base came from this host.
- Apps never lists buildx's builder, and its name shows as Docker writes it. Settings › Disk shows the image builds'
  cache on Podman (none on Docker), and Clear build cache takes the builder and its volume; the next deploy makes them
  again.
- The app's tag, moved by hand to another image on the engine, shows on the app's page as "the tag has moved on" (and
  not before).
"""
import json
import re
from types import SimpleNamespace

import pytest

from e2e.engine import docker
from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique

BUILDER = "buildx_buildkit_default"
BASE_FROM = "python:3.12-alpine"
REACHABLE = "Reachable by name while building"
FROM_HERE = "is only on this host, where buildx's builder can't see it, so the build gets this host's copy"
MOVED = "the tag has moved on"

# The RUN step names this run's base, so BuildKit never answers it from an earlier run's cache (with that run's addresses).
DOCKERFILE = """FROM {base}
RUN mkdir -p /srv && echo {base} > /srv/base.txt && python3 -c "import socket; open('/srv/reached.txt', 'w').write(socket.gethostbyname('gitberth'))"
COPY marker.txt /srv/marker.txt
EXPOSE 8000
CMD ["python3", "-m", "http.server", "8000", "--directory", "/srv"]
"""


def on_podman():
    return "podman" in docker("version").lower()


def address_on(name, network="gitberth"):
    found = json.loads(docker("container", "inspect", name))[0]
    return found["NetworkSettings"]["Networks"][network]["IPAddress"]


def lan_text(gitberth, app, path):
    import urllib.request
    with urllib.request.urlopen(gitberth.lan_url(app.id) + path, timeout=10) as r:
        return r.read().decode().strip()


@pytest.fixture(scope="module")
def world(gitberth, github, standins):
    base = f"gbe2e/local-base:{unique('b')}"
    docker("pull", "-q", BASE_FROM, timeout=600)
    docker("tag", BASE_FROM, base)
    try:
        with own_apps(gitberth, standins, "engine-builds") as (page, made):
            repo = github.create_repo(unique("eb"), template="", files={
                "Dockerfile": DOCKERFILE.format(base=base), "marker.txt": "engine builds\n"})
            app = made.track(gitberth.create_git_app(page, repo.url))
            deploy = gitberth.wait_deploy(app.id, timeout=600)
            yield SimpleNamespace(page=page, made=made, app=app, base=base, deploy=deploy, log=gitberth.deploy_log(deploy["Id"]))
    finally:
        docker("rmi", base, check=False)


def test_a_build_from_an_image_only_this_host_has_reaches_containers_by_name(world, gitberth):
    w = world
    assert w.deploy["Status"] == "Succeeded", w.log[-3000:]
    assert lan_text(gitberth, w.app, "/marker.txt") == "engine builds"
    # The RUN step found Gitberth's own container by its name: its address on Gitberth's network.
    assert lan_text(gitberth, w.app, "/reached.txt") == address_on("gitberth")
    assert REACHABLE in w.log, w.log[-3000:]
    assert "can't reach the other containers by name" not in w.log, w.log[-3000:]
    if on_podman():
        assert f"{w.base} {FROM_HERE}" in w.log, w.log[-3000:]
        # buildx's builder runs on Gitberth's network.
        assert "gitberth" in json.loads(docker("container", "inspect", BUILDER))[0]["NetworkSettings"]["Networks"]


def test_buildxs_builder_is_no_app_and_its_cache_is_shown_and_cleared(world, gitberth):
    w = world
    page = w.page
    gitberth.open(page, "/apps")
    body = until(lambda: (lambda text: text if w.app.name in text else None)(page.inner_text("body")), 60, "the Apps list with the app")
    assert BUILDER not in body
    # Every image name as Docker writes it: none of Podman's docker.io/library/... on the list.
    assert "docker.io/" not in body, re.findall(r"docker\.io/\S+", body)

    row = page.locator("#build-cache")
    line = page.locator("#build-cache-buildx")

    def shown():
        # Settings › Disk reads the cache once it's open: open again until the line has a size.
        gitberth.open(page, "/settings")
        row.wait_for()
        until(lambda: "Adding it up" not in row.inner_text(), 30, "the build cache's size", seen=row.inner_text)
        return line.count() > 0 and re.search(r"[\d.]+ (B|KB|MB|GB)", line.inner_text())

    if not on_podman():
        assert not shown()
        return
    until(shown, 90, "the image builds' cache line", interval=5, seen=lambda: row.inner_text())
    assert line.inner_text().startswith(f"Image builds ({BUILDER}): "), line.inner_text()
    row.get_by_role("button", name="Clear build cache").click()
    dialog = page.locator(".mud-dialog")
    dialog.wait_for()
    assert f"the image builds' in {BUILDER}" in dialog.inner_text(), dialog.inner_text()
    dialog.get_by_role("button", name="Clear build cache").click()
    said = gitberth.snackbar(page, r"^(Cleared the build cache|Docker didn't|A build is running|.+so the cache wasn't cleared)", timeout=120_000)
    assert said.startswith("Cleared the build cache"), said
    assert docker("container", "inspect", BUILDER, check=False).strip() in ("", "[]")
    assert docker("volume", "inspect", f"{BUILDER}_state", check=False).strip() in ("", "[]")


def test_a_tag_moved_by_hand_shows_on_the_apps_page(world, gitberth, engine):
    w = world
    page = w.page
    runs = engine.inspect(w.app.container)
    tag = runs["Config"]["Image"]
    # Not before it moves: the tag names the image the app runs (the Image row shows once the page has the app).
    gitberth.open(page, f"/apps/{w.app.key}")
    page.locator("dl.gb-kv dt", has_text="Image").first.wait_for(timeout=30_000)
    assert MOVED not in page.inner_text("body"), "the app's page says the tag has moved on before it did"
    before = docker("image", "inspect", "--format", "{{.Id}}", tag).strip()
    docker("tag", BASE_FROM, tag)
    try:
        def says():
            gitberth.open(page, f"/apps/{w.app.key}")
            return MOVED in page.inner_text("body")
        until(says, 120, "the app's page to say the tag has moved on", interval=5)
    finally:
        docker("tag", before, tag)
