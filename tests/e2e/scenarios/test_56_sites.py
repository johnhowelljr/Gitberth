"""Scenario 56: sites, Netlify-Drop style: a folder put up at its own name under one domain, through one catch-all route.

- The Sites page takes the domain (a zone of the stand-in's account): one route `*.zone` to Gitberth's edge, after every
  other route, and one proxied DNS record `*.zone` to the tunnel, marked Added by Gitberth. The page says Routed.
- A script puts up a site with an Operate token (POST /api/v1/sites?name=hello): the answer has its address, and
  https://hello.zone/ is served through Cloudflare's edge and the tunnel: a page by its address or without .html, a folder
  after the slash, its dotfiles never, a missing address (and a name with no site) Gitberth's "Nothing here", every answer
  with max-age=0. Its next version is served at once, and a roll back serves the first again.
- A site dropped in the browser (Choose a file on the Sites page) is named after its file, and served; renamed on its
  page, the new name answers and the old one doesn't.
- A project (a Dockerfile) put up with an Admin token becomes an app with the name, and its name reaches the app.
- The edge notes a site's visits: Gitberth reads them (every minute), and the API says the site's last visit and when it
  goes at the end of its time to live; an app's site name has none.
- Deleted, a site's address stops answering. Taken off the domain, the catch-all route and its record go.
- Under two domains (Settings › Sites): each has its catch-all route and record, and the real edge answers a site only
  under its own domain (a name under the other is "Nothing here"). A site put up with ?domain= goes there; one moved
  (POST .../move) answers under its new domain only; a domain taken off sends its sites to the default.

Left to the unit tests (SitesTests, SitesPagesComponentTests): names, what an upload is, packing, the route's place, the
keeper, the pages.
"""
import json
import os
import re
import tempfile

from e2e.net import call
from e2e.wait import until
from test_12_commit_statuses import domains_turned_on
from test_29_mcp import make_token
from test_46_uploads import choose_files, flat, multipart, zip_bytes


def low(result):
    return {k.lower(): v for k, v in (result.get("headers") or {}).items()}


def site_api(gitberth, token, path, method="POST", filename=None, data=None, timeout=600):
    """A request to the sites' API with the token: (status, the JSON answer or the text)."""
    headers = {"Authorization": f"Bearer {token}"}
    body = None
    if data is not None:
        body, kind = multipart(filename, data)
        headers["Content-Type"] = kind
    status, _, text = call(method, gitberth.url(path), body=body, headers=headers, timeout=timeout)
    try:
        return status, json.loads(text)
    except ValueError:
        return status, text


def visit_until(cloudflare, url, check, what, timeout=90):
    return until(lambda: (lambda r: r if check(r) else None)(cloudflare.visit(url)), timeout, what, interval=1,
                 seen=lambda: (lambda r: {"status": r.get("status"), "body": (r.get("body") or "")[:200], "error": r.get("error")})(cloudflare.visit(url)))


def test_a_folder_gets_its_own_address_under_the_sites_domain(page, new_page, gitberth, cloudflare, uniq):
    zone = f"{uniq('st')}.test"
    wildcard = f"*.{zone}"
    cloudflare.zone(zone)
    token = admin = None
    made_app = None
    with domains_turned_on(gitberth, new_page, cloudflare):
        try:
            # ---- The domain ----
            gitberth.open(page, "/sites")
            page.locator("#sites-domain-input").fill(zone)
            page.locator("#sites-domain").get_by_role("button", name="Save").click()
            said = gitberth.snackbar(page, "The sites live under|Gitberth")
            assert said.startswith(f"The sites live under {zone}"), said
            rules = until(lambda: cloudflare.rules_for(wildcard), 60, "the catch-all route", seen=cloudflare.ingress)
            ingress = cloudflare.ingress()
            assert ingress[-2].get("hostname") == wildcard and "hostname" not in ingress[-1], ingress
            assert re.fullmatch(r"http://(127\.0\.0\.1:\d+|gitberth-edge:80)", rules[0]["service"]), rules
            record = until(lambda: cloudflare.dns_records(wildcard), 60, "the catch-all DNS record", seen=cloudflare.dns_records)[0]
            assert (record["type"], record["proxied"], record["comment"]) == ("CNAME", True, "Added by Gitberth"), record
            assert record["content"].endswith(".cfargotunnel.com"), record

            def routed():
                line = page.locator(".gb-sites-domain").inner_text()
                if "Routed" in line:
                    return True
                page.get_by_role("button", name="Check again").first.click()
                return False

            until(routed, 90, "the Sites page to say Routed", interval=3, seen=lambda: page.locator("main").inner_text()[:600])

            # ---- A site from a script ----
            token, _ = make_token(gitberth, page, uniq("sites"), "Operate")
            files = [("index.html", "<h1>hello v1</h1>"), ("about.html", "about us"), ("docs/index.html", "the docs"), (".env", "SECRET=1"),
                     ("404.html", "our own 404")]
            status, put = site_api(gitberth, token, "/api/v1/sites?name=hello", filename="hello.zip", data=zip_bytes(files))
            assert status == 200, put
            assert put["created"] is True and put["site"]["address"] == f"https://hello.{zone}", put
            assert put["site"]["version"]["files"] == 4, put
            url = put["site"]["address"]
            cloudflare.wait_runs()
            home = visit_until(cloudflare, url + "/", lambda r: r["status"] == 200 and "hello v1" in (r["body"] or ""), "the site's page")
            assert "max-age=0" in low(home).get("cache-control", ""), home
            assert "about us" in cloudflare.visit(url + "/about")["body"]
            assert "about us" in cloudflare.visit(url + "/about.html")["body"]
            folder = cloudflare.visit(url + "/docs")
            assert folder["status"] == 301 and low(folder).get("location") == "/docs/", folder
            assert "the docs" in cloudflare.visit(url + "/docs/")["body"]
            hidden = cloudflare.visit(url + "/.env")
            assert hidden["status"] == 404 and "SECRET" not in (hidden["body"] or ""), hidden
            own = cloudflare.visit(url + "/nope")
            assert own["status"] == 404 and "our own 404" in own["body"], own
            nobody = cloudflare.visit(f"https://nobody-here.{zone}/")
            assert nobody["status"] == 404 and "Nothing here" in nobody["body"], nobody

            # The edge noted those visits, and Gitberth reads them every minute: the site's last visit, and when it goes.
            def visited():
                status, detail = site_api(gitberth, token, "/api/v1/sites/hello", method="GET")
                return detail["site"] if status == 200 and detail["site"].get("visited_at") else None
            seen = until(visited, 100, "the site's visits to be read", interval=3,
                         seen=lambda: site_api(gitberth, token, "/api/v1/sites/hello", method="GET"))
            assert seen["expires_at"], seen

            # The same files again change nothing; a new version is served at once.
            status, same = site_api(gitberth, token, "/api/v1/sites/hello", filename="hello.zip", data=zip_bytes(files))
            assert status == 200 and same["unchanged"] is True, same
            status, v2 = site_api(gitberth, token, "/api/v1/sites/hello", filename="hello.zip", data=zip_bytes([("index.html", "<h1>hello v2</h1>")]))
            assert status == 200 and v2["created"] is False, v2
            visit_until(cloudflare, url + "/", lambda r: "hello v2" in (r["body"] or ""), "the new version")
            status, detail = site_api(gitberth, token, "/api/v1/sites/hello", method="GET")
            assert status == 200 and len(detail["versions"]) == 2, detail
            first = next(v for v in detail["versions"] if not v["current"])
            status, back = site_api(gitberth, token, f"/api/v1/sites/hello/rollback?version={first['id']}")
            assert status == 200, back
            visit_until(cloudflare, url + "/", lambda r: "hello v1" in (r["body"] or ""), "the version rolled back to")

            # ---- A site dropped in the browser ----
            gitberth.open(page, "/sites")
            with tempfile.TemporaryDirectory() as tmp:
                path = os.path.join(tmp, "Browser Site.zip")
                with open(path, "wb") as f:
                    f.write(zip_bytes([("index.html", "<p>from the browser</p>")]))
                choose_files(page, page.locator("#gb-sites-zone").get_by_role("button", name="Choose a file"), [path])
                banner = page.locator(".gb-banner", has_text="is up")
                banner.wait_for(timeout=60_000)
                assert "browser-site" in flat(banner.inner_text()), banner.inner_text()
            visit_until(cloudflare, f"https://browser-site.{zone}/", lambda r: "from the browser" in (r["body"] or ""), "the dropped site")
            assert page.locator(".gb-sites-row", has_text="browser-site").count() == 1

            gitberth.open(page, "/sites/browser-site")
            page.locator("#site-name").fill("renamed")
            page.get_by_role("button", name="Rename").click()
            gitberth.snackbar(page, "is renamed now")
            visit_until(cloudflare, f"https://renamed.{zone}/", lambda r: "from the browser" in (r["body"] or ""), "the renamed site")
            assert cloudflare.visit(f"https://browser-site.{zone}/")["status"] == 404

            # ---- A project becomes an app with the name ----
            admin, _ = make_token(gitberth, page, uniq("sitesa"), "Admin")
            project = [("Dockerfile", "FROM nginx:stable-alpine\nCOPY index.html /usr/share/nginx/html/index.html\nEXPOSE 80\n"),
                       ("index.html", "<p>served by an app</p>")]
            status, refused = site_api(gitberth, token, "/api/v1/sites?name=boxed", filename="boxed.zip", data=zip_bytes(project))
            assert status == 400 and "Admin" in json.dumps(refused), refused
            status, made = site_api(gitberth, admin, "/api/v1/sites?name=boxed&wait=true", filename="boxed.zip", data=zip_bytes(project))
            assert status == 200 and made["site"]["kind"] == "app" and made["deploy"]["status"] == "Succeeded", made
            made_app = gitberth.app("boxed")
            visit_until(cloudflare, f"https://boxed.{zone}/", lambda r: "served by an app" in (r["body"] or ""), "the app's site name", timeout=120)
            status, boxed = site_api(gitberth, token, "/api/v1/sites/boxed", method="GET")
            assert status == 200 and "expires_at" not in boxed["site"], boxed  # an app's site name has no time to live

            # ---- Deleted, its address stops answering ----
            status, gone = site_api(gitberth, token, "/api/v1/sites/hello", method="DELETE")
            assert status == 200, gone
            visit_until(cloudflare, url + "/", lambda r: r["status"] == 404 and "Nothing here" in (r["body"] or ""), "the deleted site to stop answering")
        finally:
            if made_app is not None:
                gitberth.delete_app(page, made_app)
            if token is not None:
                for name in ("hello", "renamed"):
                    site_api(gitberth, token, f"/api/v1/sites/{name}", method="DELETE")
            # Taken off the domain: the catch-all route and the DNS record Gitberth added go.
            remove_domain(gitberth, page, zone)
    until(lambda: not cloudflare.rules_for(wildcard), 60, "the catch-all route to go", seen=cloudflare.ingress)
    until(lambda: not cloudflare.dns_records(wildcard), 60, "the catch-all record to go", seen=cloudflare.dns_records)


def remove_domain(gitberth, page, zone):
    """Settings › Sites › Remove on the domain's row, and Remove in the question that follows (when it's still there)."""
    gitberth.open(page, "/settings")
    row = page.locator(f"#set-sites-domains .gb-sites-dom[data-domain='{zone}']")
    if row.count() == 0:
        return
    row.get_by_role("button", name="Remove").click()
    page.locator(".mud-dialog").get_by_role("button", name="Remove").click()
    gitberth.snackbar(page, "The sites are off")


def add_domain(gitberth, page, zone, button):
    """Settings › Sites: a domain typed in, and Save (the first) or Add (another)."""
    gitberth.open(page, "/settings")
    page.locator("#set-sites-domain-input").fill(zone)
    page.locator("#set-sites-domain").get_by_role("button", name=button).click()
    said = gitberth.snackbar(page, "The sites live under|Sites can live under|Gitberth")
    assert zone in said, said


def test_sites_under_two_domains_answer_only_under_their_own(page, new_page, gitberth, cloudflare, uniq):
    first, second = f"{uniq('sa')}.test", f"{uniq('sb')}.test"
    cloudflare.zone(first)
    cloudflare.zone(second)
    token = None
    with domains_turned_on(gitberth, new_page, cloudflare):
        try:
            add_domain(gitberth, page, first, "Save")
            until(lambda: cloudflare.rules_for(f"*.{first}"), 60, "the first catch-all route", seen=cloudflare.ingress)
            token, _ = make_token(gitberth, page, uniq("twodom"), "Operate")
            # A site from before there's a second domain: the edge marks its folder when the second comes.
            status, early = site_api(gitberth, token, "/api/v1/sites?name=early", filename="early.zip", data=zip_bytes([("index.html", "<p>early bird</p>")]))
            assert status == 200 and early["site"]["address"] == f"https://early.{first}", early

            add_domain(gitberth, page, second, "Add")
            until(lambda: cloudflare.rules_for(f"*.{second}"), 60, "the second catch-all route", seen=cloudflare.ingress)
            until(lambda: cloudflare.dns_records(f"*.{second}"), 60, "the second catch-all record", seen=cloudflare.dns_records)
            hosts = [r.get("hostname") for r in cloudflare.ingress()]
            assert hosts[-3:] == [f"*.{first}", f"*.{second}", None], hosts
            status, listed = site_api(gitberth, token, "/api/v1/sites", method="GET")
            assert status == 200 and listed["domains"] == [first, second] and listed["domain"] == first, listed

            # Put up under the second: there, and "Nothing here" under the first.
            status, one = site_api(gitberth, token, f"/api/v1/sites?name=one&domain={second}", filename="one.zip", data=zip_bytes([("index.html", "<p>site one</p>")]))
            assert status == 200 and one["site"]["domain"] == second and one["site"]["address"] == f"https://one.{second}", one
            cloudflare.wait_runs()
            visit_until(cloudflare, f"https://one.{second}/", lambda r: r["status"] == 200 and "site one" in (r["body"] or ""), "one under the second domain")
            wrong = cloudflare.visit(f"https://one.{first}/")
            assert wrong["status"] == 404 and "Nothing here" in (wrong["body"] or "") and "site one" not in (wrong["body"] or ""), wrong
            # Replaced by the address its answer had: a new version there; never a new site for one that's gone.
            status, again = site_api(gitberth, token, f"/api/v1/sites?replace={one['site']['address']}/", filename="one.zip", data=zip_bytes([("index.html", "<p>site one, again</p>")]))
            assert status == 200 and again["created"] is False and again["site"]["address"] == f"https://one.{second}", again
            visit_until(cloudflare, f"https://one.{second}/", lambda r: "site one, again" in (r["body"] or ""), "the replaced site")
            status, gone = site_api(gitberth, token, f"/api/v1/sites?replace=nobody.{second}", filename="x.zip", data=zip_bytes([("index.html", "x")]))
            assert status == 404 and "no site at nobody" in json.dumps(gone), gone
            status, other = site_api(gitberth, token, "/api/v1/sites?replace=one.elsewhere.test", filename="x.zip", data=zip_bytes([("index.html", "x")]))
            assert status == 400, other
            # The early one, marked when the second came: under the first only.
            visit_until(cloudflare, f"https://early.{first}/", lambda r: r["status"] == 200 and "early bird" in (r["body"] or ""), "the early site")
            assert cloudflare.visit(f"https://early.{second}/")["status"] == 404

            # Moved to the second: the name stays, the address moves.
            status, moved = site_api(gitberth, token, f"/api/v1/sites/early/move?domain={second}")
            assert status == 200 and moved["site"]["address"] == f"https://early.{second}", moved
            visit_until(cloudflare, f"https://early.{second}/", lambda r: r["status"] == 200 and "early bird" in (r["body"] or ""), "the moved site")
            visit_until(cloudflare, f"https://early.{first}/", lambda r: r["status"] == 404, "the moved site to leave the first domain")

            # The second taken off: its sites go under the first, and its route and record go.
            remove_domain(gitberth, page, second)
            until(lambda: not cloudflare.rules_for(f"*.{second}"), 60, "the second catch-all route to go", seen=cloudflare.ingress)
            until(lambda: not cloudflare.dns_records(f"*.{second}"), 60, "the second catch-all record to go", seen=cloudflare.dns_records)
            status, one_now = site_api(gitberth, token, "/api/v1/sites/one", method="GET")
            assert status == 200 and one_now["site"]["address"] == f"https://one.{first}", one_now
            visit_until(cloudflare, f"https://one.{first}/", lambda r: r["status"] == 200 and "site one" in (r["body"] or ""), "one under the first domain")
        finally:
            if token is not None:
                for name in ("one", "early"):
                    site_api(gitberth, token, f"/api/v1/sites/{name}", method="DELETE")
            remove_domain(gitberth, page, second)
            remove_domain(gitberth, page, first)
    until(lambda: not cloudflare.rules_for(f"*.{first}"), 60, "the first catch-all route to go", seen=cloudflare.ingress)
