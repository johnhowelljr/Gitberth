"""Not a scenario (no test_ prefix, so a run of the scenarios never collects it): the apps the UI tests
(tests/Gitberth.UiTests) expect on the Gitberth they drive, made in a fresh rig before they run. `run.sh ui` runs it
through rig/inner.sh ui-setup, which then starts the rest by hand.

The UI tests were written against a long-lived install, and name what it had: two Git apps, orb and kanban, pinned to
the menu, on host ports 3000 and 3001 (the Network page's checks), kanban with variables (one with a long name, for the
Environment tab's layout) and deploys (a deploy page's link back); the shared Postgres, the samples, Gitberth itself
and the tunnel are the shell's part (inner.sh). Here both apps are the rig's test app from the GitHub stand-in, listening
on 3000: Gitberth offers a container's own port as its host port when it's free, else the next one up, so orb (made
first, app 1) gets 3000 and kanban 3001. Nothing here is tracked for removal (the apps fixture): the apps stay for the
UI tests, and the rig's next reset takes them away."""
from e2e.github_reports import set_variables, wait_deployment
from e2e.wait import until

TESTAPP = "/e2e/apps/testapp/Dockerfile"
VARIABLES = [
    {"name": "KANBAN_BOARD_COLUMN_LIMITS_FOR_EVERY_SWIMLANE_AND_TEAM_VIEW", "value": "todo=10,doing=3,done=50"},
    {"name": "BOARD_TITLE", "value": "Kanban"},
]


def on_port_3000():
    """The test app's Dockerfile, listening on 3000 (its PORT) and saying so."""
    with open(TESTAPP, encoding="utf-8") as f:
        text = f.read()
    assert "EXPOSE 8080" in text, text
    return text.replace("EXPOSE 8080", "ENV PORT=3000\nEXPOSE 3000")


def pin(gitberth, page, app):
    """The app page's More actions > Pin to the menu, unless it's pinned already; then it's in the menu."""
    gitberth.open(page, f"/apps/{app.key}")
    page.locator("button[aria-label='More actions']").first.click()
    items = page.locator(".mud-menu-item:visible")
    items.first.wait_for(timeout=15_000)
    pin_item = items.filter(has_text="Pin to the menu")
    if pin_item.count():
        pin_item.first.click()
    else:
        page.keyboard.press("Escape")
    nav = page.locator("nav[aria-label='Pinned apps'] .gb-nav-app").filter(has_text=app.name)
    until(lambda: nav.count() > 0, 30, f"{app.name} in the menu's pinned apps",
          seen=lambda: page.locator("nav[aria-label='Pinned apps']").all_inner_texts())


def test_orb_and_kanban_git_apps_pinned_on_ports_3000_and_3001(gitberth, github, engine, page):
    dockerfile = on_port_3000()
    made = {}
    for name, port in (("orb", 3000), ("kanban", 3001)):
        repo = github.create_repo(name, files={"Dockerfile": dockerfile, "marker.txt": f"{name} v1"})
        app = gitberth.create_git_app(page, repo.url)
        assert (app.name, app.key) == (name, f"gb-{name}"), (app.name, app.key)
        gitberth.wait_deploy(app.id, timeout=600)
        ports = engine.host_ports(app.key)
        assert port in ports.get("3000/tcp", []), f"{name} should be on host port {port}: {ports}"
        made[name] = app
    wait_deployment(gitberth, set_variables(gitberth, page, made["kanban"], VARIABLES))
    for app in made.values():
        pin(gitberth, page, app)
