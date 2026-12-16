"""Scenario 58: guest passes, Gitberth from anywhere for someone with a pass's address and key.

- Settings › Guest passes makes a pass under the sites' domain: its address (8 random hex digits) and its key (256 hex
  characters), shown once. The tunnel gets a route for the address to Gitberth, with the pass's marker host, ahead of
  the sites' catch-all.
- Through Cloudflare's edge and the tunnel: the address asks for the key; a wrong one is counted; the right one signs the
  guest in (a cookie for that address), and Gitberth's UI answers it there, but not its API.
- Revoked in Settings, the guest's sign-in stops, and the route goes. Another pass's third wrong key ends it, and its
  route goes too.

Left to the unit tests (GuestPassesTests, GuestPassesSectionTests): one-time keys, the time a pass is open, the
gate's every answer, the routes' plan, and what a guest can't do in Settings.
"""
import re
from urllib.parse import quote

from e2e.wait import until
from test_12_commit_statuses import domains_turned_on
from test_56_sites import add_domain, low, remove_domain


def make_pass(gitberth, page):
    """Settings › Guest passes › Create guest pass, as it's set (until revoked, open 1 hour): (address, key)."""
    gitberth.open(page, "/settings")
    section = page.locator("#guests")
    section.get_by_role("button", name="Create guest pass").click()
    key = section.locator("#guests-made-key")
    key.wait_for()
    address = section.locator("#guests-made-address").inner_text().strip()
    secret = key.inner_text().strip()
    assert re.fullmatch(r"https://[0-9a-f]{8}\.[a-z0-9.-]+", address), address
    assert re.fullmatch(r"[0-9a-f]{256}", secret), len(secret)
    return address, secret


def give_key(cloudflare, address, key):
    return cloudflare.visit(address + "/_guest/key", method="POST", headers={"Content-Type": "application/x-www-form-urlencoded"},
                            body="key=" + quote(key))


def cookie_of(result):
    found = low(result).get("set-cookie")
    for line in (found if isinstance(found, list) else [found or ""]):
        for part in str(line).split("\n"):
            if part.startswith("gitberth.auth="):
                return part.split(";")[0]
    return None


def test_a_guest_pass_signs_someone_in_from_anywhere_until_it_ends(page, new_page, gitberth, cloudflare, uniq):
    zone = f"{uniq('gp')}.test"
    cloudflare.zone(zone)
    with domains_turned_on(gitberth, new_page, cloudflare):
        try:
            add_domain(gitberth, page, zone, "Save")
            until(lambda: cloudflare.rules_for(f"*.{zone}"), 60, "the sites' catch-all route", seen=cloudflare.ingress)

            address, key = make_pass(gitberth, page)
            host = address.removeprefix("https://")
            label = host.split(".")[0]
            rule = until(lambda: cloudflare.rules_for(host), 60, "the guest pass's route", seen=cloudflare.ingress)[0]
            assert rule["originRequest"]["httpHostHeader"] == f"g-{label}.guest.gitberth.invalid", rule
            hosts = [r.get("hostname") for r in cloudflare.ingress()]
            assert hosts.index(host) < hosts.index(f"*.{zone}"), hosts
            cloudflare.wait_runs()

            # The address asks for the key, and nothing else.
            prompt = until(lambda: (r := cloudflare.visit(address + "/apps")) and r["status"] == 200 and "Sign in with a guest pass" in (r["body"] or "") and r,
                           90, "the key prompt", seen=lambda: cloudflare.visit(address + "/"))
            assert "no-store" in low(prompt).get("cache-control", ""), prompt

            # A wrong key is counted; the right one signs the guest in, and Gitberth answers them there.
            wrong = give_key(cloudflare, address, "0" * 256)
            assert wrong["status"] == 401 and "2 more wrong keys end the pass" in wrong["body"], wrong
            right = give_key(cloudflare, address, key)
            assert right["status"] == 302 and low(right).get("location") == "/", right
            cookie = cookie_of(right)
            assert cookie, right
            home = cloudflare.visit(address + "/", headers={"Cookie": cookie})
            assert home["status"] == 200 and "blazor.web" in (home["body"] or ""), home
            api = cloudflare.visit(address + "/api/v1/tools", headers={"Cookie": cookie})
            assert api["status"] == 404, api

            # Revoked: the guest's sign-in stops at once, and the route goes.
            gitberth.open(page, "/settings")
            page.locator(f".gb-guest-row[data-guest='{label}']").get_by_role("button", name="Revoke").click()
            gitberth.snackbar(page, "no longer lets anyone in")
            after = cloudflare.visit(address + "/", headers={"Cookie": cookie})
            assert after["status"] == 404, after
            until(lambda: not cloudflare.rules_for(host), 60, "the revoked pass's route to go", seen=cloudflare.ingress)

            # Another pass, three wrong keys: it ends, and its route goes.
            other, _ = make_pass(gitberth, page)
            other_host = other.removeprefix("https://")
            until(lambda: cloudflare.rules_for(other_host), 60, "the second pass's route", seen=cloudflare.ingress)
            cloudflare.wait_runs()
            until(lambda: cloudflare.visit(other + "/")["status"] == 200, 90, "the second pass's prompt", seen=lambda: cloudflare.visit(other + "/"))
            give_key(cloudflare, other, "1" * 256)
            second = give_key(cloudflare, other, "2" * 256)
            assert second["status"] == 401 and "One more wrong key ends the pass" in second["body"], second
            third = give_key(cloudflare, other, "3" * 256)
            assert third["status"] == 404 and "any more" in third["body"], third
            until(lambda: not cloudflare.rules_for(other_host), 60, "the ended pass's route to go", seen=cloudflare.ingress)
        finally:
            remove_domain(gitberth, page, zone)
