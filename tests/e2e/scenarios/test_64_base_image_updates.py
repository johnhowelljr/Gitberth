"""Scenario 64: base image updates (a Git app rebuilt when an image its Dockerfile starts from gets a new build).

A registry in the rig's engine (Docker's own registry image, on port 5064) holds the base image, localhost:5064/gbe2e/
base64:1 (python:3.12-alpine with a label saying which build it is). A Git app's Dockerfile starts FROM it:
- its first deploy keeps the base image with the build of it it used (the registry's digest), and its log says it;
- the tag moves to a new build in the registry (the engine's own tag goes back to the first build, so only a pull gets
  the new one); Check now on its Overview's Base images card finds it: "Base image update: localhost:5064/gbe2e/base64:1",
  also on the dashboard, with Rebuild;
- Rebuild deploys the same commit again, trigger Base image update, with the base pulled: the new image carries the new
  build's label, the app keeps the new digest, its log and Recent deploys say the base has a new build, and the card
  says it's up to date.
"""
import json

from e2e.engine import DockerError, docker
from e2e.wait import until

REGISTRY = "gbe2e-registry64"
PORT = 5064
BASE = f"localhost:{PORT}/gbe2e/base64:1"


def build_base(build):
    """The base image's build number `build`: python:3.12-alpine with a label saying it. Returns its image ID."""
    docker("build", "-t", BASE, "-", input=f'FROM python:3.12-alpine\nLABEL gbe2e.base="{build}"\n', timeout=300)
    return docker("image", "inspect", "--format", "{{.Id}}", BASE).strip()


def push():
    """Pushes the base to the rig's registry (which may take a moment to take the first push), and returns its digest there."""
    def pushed():
        try:
            docker("push", BASE, timeout=180)
            return True
        except DockerError:
            return False

    until(pushed, 90, f"{BASE} to be pushed to the rig's registry")
    digests = json.loads(docker("image", "inspect", "--format", "{{json .RepoDigests}}", BASE))
    found = [d.split("@", 1)[1] for d in digests if d.startswith(f"localhost:{PORT}/gbe2e/base64@")]
    assert found, digests
    return found[0]


def kept(gitberth, slug):
    return json.loads(gitberth.db.app(slug)["BaseImages"] or "[]")


def label_of(image):
    return docker("image", "inspect", "--format", '{{index .Config.Labels "gbe2e.base"}}', image).strip()


def test_a_new_build_of_a_base_image_is_told_and_rebuild_builds_the_same_commit_on_it(page, gitberth, github, engine, apps, uniq):
    try:
        docker("rm", "-f", REGISTRY, check=False)
        docker("run", "-d", "--name", REGISTRY, "-p", f"{PORT}:5000", "registry:2", timeout=300)
        first_id = build_base(1)
        first = push()

        dockerfile = (f"FROM {BASE}\nWORKDIR /app\nCOPY . .\n# gitberth:build-args\nRUN python3 /app/build_info.py > /app/build.json\n"
                      "EXPOSE 8080\nVOLUME /data\nCMD [\"python3\", \"-u\", \"/app/server.py\"]\n")
        repo = github.create_repo(uniq("bi"), files={"Dockerfile": dockerfile, "marker.txt": "base v1"})
        app = apps.track(gitberth.create_git_app(page, repo.url))
        one = gitberth.wait_deploy(app.id, timeout=420)
        commit = one["CommitSha"]
        assert [(b["reference"], b["digest"]) for b in kept(gitberth, app.slug)] == [(BASE, first)], kept(gitberth, app.slug)
        assert f"Base images: {BASE} (" in gitberth.deploy_log(one["Id"])
        assert label_of(gitberth.db.app(app.slug)["CurrentImage"]) == "1"

        # A new build of the tag in the registry; the engine's own tag goes back to the first build.
        build_base(2)
        second = push()
        assert second != first
        docker("tag", first_id, BASE)

        # Check now on the Overview's Base images card finds it.
        gitberth.open(page, f"/apps/{app.key}")
        card = page.locator("section.gb-card", has=page.locator("#base-images"))
        card.wait_for(timeout=60_000)
        card.get_by_role("button", name="Check now", exact=True).click()
        update = card.locator("#base-image-update")
        update.wait_for(timeout=60_000)
        assert update.inner_text().strip() == f"Base image update: {BASE}", update.inner_text()

        # The dashboard says it too, with Rebuild.
        gitberth.open(page, "/")
        row = page.locator(f"#dash-base-images [data-app='{app.key}']")
        row.wait_for(timeout=60_000)
        assert f"Base image update: {BASE}" in row.inner_text(), row.inner_text()
        assert row.get_by_role("button", name="Rebuild", exact=True).is_visible()

        # Rebuild, from the app's card: the same commit, built again with the base pulled.
        gitberth.open(page, f"/apps/{app.key}")
        card.get_by_role("button", name="Rebuild", exact=True).click()
        two = gitberth.wait_deploy(app.id, after=one["Id"], timeout=420)
        assert (two["Trigger"], two["CommitSha"], two["RebuiltFor"]) == ("BaseImage", commit, BASE), two
        log = gitberth.deploy_log(two["Id"])
        assert f"{BASE} has a new build: the commit {app.name} runs is built again, with its base images pulled" in log, log[-3000:]
        assert f"Base images: {BASE} ({second[7:11]}\u2026)." in log, log[-3000:]
        row = gitberth.db.app(app.slug)
        assert row["CurrentCommit"] == commit
        assert label_of(row["CurrentImage"]) == "2"
        assert [(b["reference"], b["digest"]) for b in kept(gitberth, app.slug)] == [(BASE, second)], kept(gitberth, app.slug)

        # Recent deploys says why, and the card is up to date.
        gitberth.open(page, "/")
        recent = page.locator("main")
        until(lambda: f"{BASE} has a new build" in recent.inner_text(), 60, "Recent deploys to say the base has a new build",
              seen=lambda: recent.inner_text()[:2000])
        gitberth.open(page, f"/apps/{app.key}")
        card.wait_for(timeout=60_000)
        until(lambda: "Up to date" in card.inner_text(), 60, "the card to say it's up to date", seen=lambda: card.inner_text())
        assert card.locator("#base-image-update").count() == 0
        assert not gitberth.errors(page), gitberth.errors(page)
    finally:
        docker("rm", "-f", REGISTRY, check=False)
        docker("image", "rm", "-f", BASE, check=False)
