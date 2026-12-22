"""Scenario 63: vercel.json's build switches (Vercel parity, batch 2).

- vercel.json's ignoreCommand runs before an automatic deploy of a new commit, in a throwaway container with the
  commit's history: a docs-only commit it says to skip (exit 0) ends Skipped with its reason, the app keeps running its
  commit, and GitHub gets a success that says why; a commit that changes the app (exit 1) is built. The Settings tab
  says vercel.json's command is used.
- git.deploymentEnabled turns a branch pattern off: a new commit on such a branch makes no preview, while another
  branch's does. The Settings tab says which branches get no previews.
- vercel.json's images (the image half): a static site's /_vercel/image?url=/photo.jpg&w=640 answers the photo resized
  to 640 wide (WebP for an Accept that asks, the photo's own JPEG otherwise) with Vercel's headers, through Gitberth's
  image front and imgproxy, which its deploy made; a width not in sizes answers 400, and so does a remote URL off the list.
"""
import json
import struct
import urllib.error
import urllib.request

from e2e.github_reports import context, wait_status
from e2e.net import get, get_json
from e2e.wait import until

IGNORE = "git diff --quiet HEAD^ HEAD -- . ':!docs'"


def marker_of(url):
    return (get_json(url.rstrip("/") + "/") or {}).get("marker")


def test_vercel_jsons_ignore_command_skips_a_docs_commit_and_builds_a_code_commit(page, gitberth, github, engine, apps, uniq):
    repo = github.create_repo(uniq("ig"), files={"marker.txt": "ignore v1", "vercel.json": json.dumps({"ignoreCommand": IGNORE})})
    first = repo.branch_sha("main")
    app = apps.track(gitberth.create_git_app(page, repo.url))
    one = gitberth.wait_deploy(app.id, timeout=420)
    url = gitberth.lan_url(app.id)
    until(lambda: marker_of(url) == "ignore v1", 60, "the first version to answer", seen=lambda: get(url))
    # The first deploy (not a new commit) never asks it, but production keeps what vercel.json says.
    assert "ignored build step" not in gitberth.deploy_log(one["Id"]).lower()
    assert json.loads(gitberth.db.app(app.slug)["VercelSwitches"]) == {"ignoreCommand": IGNORE}

    # The Settings tab: the setting is empty, and a line says vercel.json's command is used.
    gitberth.open(page, f"/apps/{app.key}/settings")
    note = page.locator("#set-ignore-step-repo")
    note.wait_for()
    assert "vercel.json's ignoreCommand is used" in note.inner_text() and IGNORE in note.inner_text(), note.inner_text()
    assert page.locator("#set-ignore-step").input_value() == ""

    # A docs-only push: the step says skip (exit 0), and the app keeps running its commit.
    docs = repo.commit({"docs/guide.md": "# Guide\n"}, message="Write the docs")["sha"]
    skipped = gitberth.wait_deploy(app.id, after=one["Id"], statuses=("Skipped",), timeout=420)
    assert (skipped["CommitSha"], skipped["Error"]) == (docs, None), skipped
    assert skipped["SkipReason"] == "The ignored build step said to skip it (exit 0)", skipped
    log = gitberth.deploy_log(skipped["Id"])
    assert f"Running the ignored build step from vercel.json: {IGNORE}" in log, log
    assert "==> Skipped: the ignored build step said to skip it (exit 0)." in log, log
    row = gitberth.db.app(app.slug)
    assert (row["CurrentCommit"], row["LastAttemptedCommit"]) == (first, docs), row
    assert marker_of(url) == "ignore v1"
    success = wait_status(repo, docs, context(app.name), "success", timeout=60)
    assert success["description"] == "Skipped: the ignored build step said to skip it", success
    # Its container is gone once it answered.
    assert not [n for n in engine.container_names(prefix="gitberth-helper-ignore-step")], "the step's container was left behind"

    # A push that changes the app: the step says build (exit 1), and the new version answers.
    code = repo.commit({"marker.txt": "ignore v2"}, message="Ship v2")["sha"]
    two = gitberth.wait_deploy(app.id, after=skipped["Id"], timeout=420)
    assert two["CommitSha"] == code, two
    assert "The ignored build step said to build it (exit 1)." in gitberth.deploy_log(two["Id"])
    until(lambda: marker_of(url) == "ignore v2", 60, "the new version to answer", seen=lambda: get(url))
    assert not gitberth.errors(page), gitberth.errors(page)


def test_a_branch_vercel_json_turns_off_gets_no_preview(page, gitberth, github, apps, uniq):
    switches = {"git": {"deploymentEnabled": {"internal-*": False}}}
    repo = github.create_repo(uniq("de"), files={"marker.txt": "production", "vercel.json": json.dumps(switches)})
    app = apps.track(gitberth.create_git_app(page, repo.url))
    gitberth.wait_deploy(app.id, timeout=420)
    assert json.loads(gitberth.db.app(app.slug)["VercelSwitches"]) == switches

    # The Settings tab says which branches get no previews.
    gitberth.open(page, f"/apps/{app.key}/settings")
    line = page.locator("[data-switch='deployment-enabled']")
    line.wait_for()
    assert "vercel.json: no previews of internal-*." in line.inner_text(), line.inner_text()

    before = github.s.seq()
    said = gitberth.set_previews(page, app, mode="Pull requests and branches")
    assert "Saved" in said, said
    listed = repo.wait_pulls_listed(since=before, timeout=90)
    repo.wait_watcher_passes(1, since=listed["seq"], timeout=90)

    # A new commit on each of two new branches: only the one vercel.json doesn't turn off gets a preview.
    repo.create_branch("internal-tools")
    repo.commit({"marker.txt": "internal"}, branch="internal-tools", message="Internal work")
    repo.create_branch("feature-x")
    repo.commit({"marker.txt": "feature"}, branch="feature-x", message="Feature work")
    gitberth.wait_preview(app.id, branch="feature-x", timeout=120)
    repo.wait_watcher_passes(2, since=github.s.seq(), timeout=90)
    assert gitberth.preview(app.id, branch="internal-tools") is None, gitberth.db.previews(app.id)
    assert not gitberth.errors(page), gitberth.errors(page)


def fetch(url, accept="*/*"):
    """(status, headers with lower-case names, bytes) of a GET; (0, {}, the error) when nothing answers."""
    try:
        with urllib.request.urlopen(urllib.request.Request(url, headers={"Accept": accept}), timeout=30) as r:
            return r.status, {k.lower(): v for k, v in r.headers.items()}, r.read()
    except urllib.error.HTTPError as e:
        return e.code, {k.lower(): v for k, v in (e.headers or {}).items()}, e.read() or b""
    except OSError as e:
        return 0, {}, str(e).encode()


def width_of(image):
    """An image's width: a JPEG's from its frame header, a WebP's from its VP8X, VP8 or VP8L chunk."""
    if image[:3] == b"\xff\xd8\xff":
        at = 2
        while at + 9 < len(image):
            marker, size = image[at + 1], struct.unpack(">H", image[at + 2:at + 4])[0]
            if marker in (0xC0, 0xC1, 0xC2):
                return struct.unpack(">H", image[at + 7:at + 9])[0]
            at += 2 + size
    if image[:4] == b"RIFF" and image[8:12] == b"WEBP":
        chunk = image[12:16]
        if chunk == b"VP8X":
            return int.from_bytes(image[24:27], "little") + 1
        if chunk == b"VP8 ":
            return struct.unpack("<H", image[26:28])[0] & 0x3FFF
        if chunk == b"VP8L":
            return (int.from_bytes(image[21:23], "little") & 0x3FFF) + 1
    return None


def test_vercel_image_resizes_a_sites_own_photo_and_refuses_what_vercel_refuses(page, gitberth, github, engine, apps, uniq):
    repo = github.create_repo(uniq("im"), template="images")
    app = apps.track(gitberth.create_git_app(page, repo.url))
    dep = gitberth.wait_deploy(app.id, timeout=420)
    log = gitberth.deploy_log(dep["Id"])
    assert "Routing from vercel.json: image resizing at /_vercel/image (widths 640, 1080)." in log, log
    # Once the deploy succeeded, its log says the helpers run (imgproxy's image is pulled the first time).
    running = "Image resizing at /_vercel/image: Gitberth's image front (gitberth-images) and imgproxy (gitberth-imgproxy) are running."
    until(lambda: running in gitberth.deploy_log(dep["Id"]), 240, "the image helpers to run", seen=lambda: gitberth.deploy_log(dep["Id"])[-800:])
    url = gitberth.lan_url(app.id).rstrip("/")
    status, _, original = fetch(url + "/photo.jpg")
    assert status == 200 and width_of(original) == 1280, (status, len(original))

    # WebP for an Accept that asks, 640 wide, with Vercel's headers.
    image = url + "/_vercel/image?url=%2Fphoto.jpg&w=640"
    until(lambda: fetch(image, "image/webp,*/*")[0] == 200, 120, "/_vercel/image to answer", seen=lambda: fetch(image, "image/webp,*/*")[:2])
    status, headers, webp = fetch(image, "image/avif,image/webp,*/*")
    assert (status, headers.get("content-type")) == (200, "image/webp"), (status, headers)
    assert width_of(webp) == 640 and len(webp) < len(original), (width_of(webp), len(webp), len(original))
    assert headers.get("cache-control") == "public, max-age=120, must-revalidate", headers
    assert headers.get("vary") == "Accept", headers
    assert headers.get("content-disposition") == 'attachment; filename="photo.webp"', headers
    assert headers.get("content-security-policy") == "script-src 'none'; frame-src 'none'; sandbox; frame-ancestors 'none'", headers
    assert headers.get("x-gitberth-cache") == "HIT", headers

    # The photo's own format for an Accept that doesn't ask, at the other width.
    status, headers, jpeg = fetch(url + "/_vercel/image?url=/photo.jpg&w=1080&q=60")
    assert (status, headers.get("content-type"), width_of(jpeg)) == (200, "image/jpeg", 1080), (status, headers, width_of(jpeg))

    # What Vercel refuses: a width not in sizes, a remote URL off the list.
    status, _, body = fetch(url + "/_vercel/image?url=/photo.jpg&w=641")
    assert (status, body.decode()) == (400, '"w" parameter (width) of 641 is not allowed'), (status, body)
    status, _, body = fetch(url + "/_vercel/image?url=https%3A%2F%2Fother.example.org%2Fa.jpg&w=640")
    assert (status, body.decode()) == (400, '"url" parameter is not allowed'), (status, body)

    # The helpers are Gitberth's own, by their names and labels.
    for name, kind in (("gitberth-images", "images"), ("gitberth-imgproxy", "imgproxy")):
        assert name in engine.container_names(prefix=name), engine.container_names(prefix="gitberth-")
        assert engine.labels(name).get("gitberth.helper") == kind, engine.labels(name)
    assert not gitberth.errors(page), gitberth.errors(page)
