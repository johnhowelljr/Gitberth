"""Scenario 74: an app's firewall through the owner's Cloudflare (G1).

A server app (tests/e2e/apps/edge) with a domain in a zone on Cloudflare's Pro plan, where the owner made a custom rule of
their own ("Block bad bots") and another Gitberth has one named as rules were before Gitberths put their IDs in them
("Gitberth: …"). Domains on with a token that has every permission, Zone WAF and Config Rules included. This Gitberth's
rules are named with its ID ("Gitberth 3fa94c21: …"), and it never touches the other two.
- On its Network tab's Firewall card: France picked from the countries list, a blocked range, an allowed address, a rate
  limit and under attack, Save firewall. The zone gets Gitberth's rules (the block rule with the allowed address left out,
  the skip past the rate limit, the rate limiting rule, the under attack configuration rule), after the owner's rule,
  which stays as it was. The card says what it added and that it's in place; the audit log has the change and each rule.
- set_app_firewall over the HTTP API changes it: the block rule changes in place (same rule), the rate limit, the skip
  and under attack go; then everything off takes Gitberth's rules out, and the owner's rule is still there.
- A token without the two permissions: Settings › Domains › Firewall isn't ready and names Zone › Zone WAF › Edit, the
  card's zone says it can't change the rules and why, and set_app_firewall says so too (nothing is written).

Left to the unit tests (FirewallTests): packing several apps into one rule per zone, splitting a long rule, the plans'
limits (the Free plan's rate limit, a full zone), the address and country parsing, the changes that touch only Gitberth's
rules, and Cloudflare's errors in plain words.
"""
import json
import re
from types import SimpleNamespace

import pytest

from e2e import audit
from e2e.net import call
from e2e.wait import until
from test_02_pull_request_previews import own_apps, unique
from test_12_commit_statuses import add_domain
from test_16_protect import domains_on
from test_29_mcp import make_token

CARD = "#gb-firewall"
CUSTOM, RATE, CONFIG = "http_request_firewall_custom", "http_ratelimit", "http_config_settings"
OWNERS = {"description": "Block bad bots", "expression": "(cf.client.bot)", "action": "block"}
# Another Gitberth's rule in the same zone, named as rules were before Gitberth put its ID in them: never this one's to touch.
THEIRS = {"description": "Gitberth: blocked countries and addresses", "expression": '(http.host in {"other.example.com"} and ip.src.country in {"RU"})', "action": "block"}


def described(rules):
    return [r.get("description") for r in rules]


def mark_of(gitberth):
    """How this Gitberth names its rules at Cloudflare: "Gitberth " and the first eight digits of its install ID."""
    return f"Gitberth {gitberth.db.setting('install.id').replace('-', '')[:8].lower()}: "


def api(gitberth, token, tool, args):
    status, _, text = call("POST", gitberth.url(f"/api/v1/tools/{tool}"), body=args, headers={"Authorization": f"Bearer {token}"}, timeout=120)
    try:
        return status, json.loads(text)
    except ValueError:
        return status, text


@pytest.fixture(scope="module")
def world(gitberth, github, cloudflare, standins):
    zone = f"{unique('fw')}.test"
    cloudflare.zone(zone, plan="pro")
    token = cloudflare.token()
    with domains_on(gitberth, gitberth.new_page, cloudflare, token):
        with own_apps(gitberth, standins, "firewall") as (page, made):
            app = made.track(gitberth.create_git_app(page, github.create_repo(unique("fwapp"), template="edge").url))
            gitberth.wait_deploy(app.id, timeout=420)
            w = SimpleNamespace(page=page, zone=zone, app=app, host=f"app.{zone}", token=token)
            add_domain(gitberth, page, app, w.host)
            w.api, _ = make_token(gitberth, page, unique("fw"), "Admin")
            w.owners = cloudflare.add_rule(zone, CUSTOM, OWNERS)
            w.theirs = cloudflare.add_rule(zone, CUSTOM, THEIRS)
            yield w
            cloudflare.change_token(token, permissions=list(cloudflare.ALL))


def test_the_card_puts_the_firewall_at_cloudflare_after_the_owners_rule(world, gitberth, cloudflare):
    w = world
    mark = audit.last_id()
    gitberth.open(w.page, f"/apps/{w.app.key}/network")
    card = w.page.locator(CARD)
    card.wait_for()
    card.locator("#fw-country").fill("Fran")
    card.locator(".gb-fw-opt[data-country='FR']").click()
    until(lambda: card.locator(".gb-fw-chip[data-country='FR']").count() == 1, 10, "France among the blocked countries", seen=card.inner_text)
    card.locator("#fw-block").fill("198.51.100.7/24")
    card.locator("#fw-allow").fill("203.0.113.7")
    card.get_by_role("radio", name="On").click()
    card.locator("#fw-requests").fill("100")
    card.locator("#fw-period").select_option("10")
    card.locator("#fw-timeout").select_option("60")
    card.get_by_role("switch", name="Under attack").click()
    card.get_by_role("button", name="Save firewall").click()
    said = gitberth.snackbar(w.page, "Saved")
    assert "Saved: the firewall is at Cloudflare." in said, (said, card.inner_text())

    custom = cloudflare.rules(w.zone, CUSTOM)
    # Its rules carry this Gitberth's ID; the owner's rule and another Gitberth's ("Gitberth: …", from before IDs) stay as they were.
    w.mark = named = mark_of(gitberth)
    assert re.fullmatch(r"Gitberth [0-9a-f]{8}: ", named), named
    assert described(custom) == ["Block bad bots", THEIRS["description"], f"{named}blocked countries and addresses", f"{named}allowed addresses skip the rate limit"], custom
    assert (custom[0]["id"], custom[0]["expression"], custom[0]["version"]) == (w.owners["id"], OWNERS["expression"], w.owners["version"]), custom[0]
    assert (custom[1]["id"], custom[1]["expression"], custom[1]["version"]) == (w.theirs["id"], THEIRS["expression"], w.theirs["version"]), custom[1]
    assert custom[2]["action"] == "block"
    assert custom[2]["expression"] == (f'(http.host in {{"{w.host}"}} and (ip.src.country in {{"FR"}} or ip.src in {{198.51.100.0/24}})'
                                       ' and not ip.src in {203.0.113.7})'), custom[2]
    assert (custom[3]["action"], custom[3]["action_parameters"]) == ("skip", {"phases": ["http_ratelimit"]}), custom[3]
    assert custom[3]["expression"] == f'(http.host in {{"{w.host}"}} and ip.src in {{203.0.113.7}})', custom[3]
    rate = cloudflare.rules(w.zone, RATE)
    assert described(rate) == [f"{named}rate limit, 100 requests per 10 seconds, then blocked for 1 minute"], rate
    assert rate[0]["ratelimit"] == {"characteristics": ["cf.colo.id", "ip.src"], "period": 10, "requests_per_period": 100, "mitigation_timeout": 60}, rate
    assert rate[0]["expression"] == f'(http.host in {{"{w.host}"}})'
    config = cloudflare.rules(w.zone, CONFIG)
    assert described(config) == [f"{named}under attack"], config
    assert (config[0]["action"], config[0]["action_parameters"]) == ("set_config", {"security_level": "under_attack"}), config
    assert config[0]["expression"] == f'(http.host in {{"{w.host}"}} and not ip.src in {{203.0.113.7}})'

    # The card says what it did, and that it's in place; the allowed range was saved from its first address.
    notes = card.locator("#gb-firewall-said").inner_text()
    assert f'Added "{named}under attack" to {w.zone}\'s configuration rules' in notes, notes
    until(lambda: "In place" in card.locator("#gb-firewall-zones").inner_text(), 20, "the card to say it's in place", seen=card.inner_text)
    assert card.locator("#fw-block").input_value() == "198.51.100.0/24"
    # The audit log: the app's firewall as saved, and each rule Gitberth added at Cloudflare.
    changed = until(lambda: audit.since(mark, "action = 'app.domain.firewall'"), 15, "the firewall change in the audit log")
    assert "blocks France" in changed[0]["summary"] and "under attack" in changed[0]["summary"], changed
    added = audit.since(mark, "action = 'cloudflare.firewall.added'")
    assert len(added) == 4, added


def test_the_api_changes_it_in_place_and_takes_it_out(world, gitberth, cloudflare):
    w = world
    block_id = cloudflare.rules(w.zone, CUSTOM)[2]["id"]
    status, body = api(gitberth, w.api, "set_app_firewall", {"app": w.app.key, "block_countries": ["FR", "RU"], "rate_limit_requests": 0, "under_attack": False})
    assert status == 200, body
    assert [c["code"] for c in body["firewall"]["block_countries"]] == ["FR", "RU"], body
    # A rate limit that's off is left out, as every null is.
    assert "rate_limit" not in body["firewall"] and body["firewall"]["under_attack"] is False, body
    assert [z["in_place"] for z in body["firewall"]["zones"]] == [True], body
    assert any(n["text"].startswith(f'Changed "{w.mark}blocked countries and addresses"') for n in body["at_cloudflare"]), body

    custom = cloudflare.rules(w.zone, CUSTOM)
    assert described(custom) == ["Block bad bots", THEIRS["description"], f"{w.mark}blocked countries and addresses"], custom
    assert custom[2]["id"] == block_id and 'ip.src.country in {"FR" "RU"}' in custom[2]["expression"], custom
    assert cloudflare.rules(w.zone, RATE) == [] and cloudflare.rules(w.zone, CONFIG) == []

    status, body = api(gitberth, w.api, "set_app_firewall", {"app": w.app.key, "block_countries": [], "block_addresses": [], "allow_addresses": []})
    assert status == 200, body
    assert any(n["text"].startswith(f'Removed "{w.mark}blocked countries and addresses"') for n in body["at_cloudflare"]), body
    assert described(cloudflare.rules(w.zone, CUSTOM)) == ["Block bad bots", THEIRS["description"]]
    status, read = api(gitberth, w.api, "get_app_firewall", {"app": w.app.key})
    assert status == 200 and read["block_countries"] == [] and read["covers"] == [w.host], read


def test_a_token_without_the_permissions_is_told_what_to_add(world, gitberth, cloudflare):
    w = world
    cloudflare.change_token(w.token, permissions=["tunnel", "dns", "zone", "access_apps", "access_org"])
    try:
        gitberth.open(w.page, "/settings")
        head = w.page.locator("#firewall")
        head.wait_for()
        section = w.page.locator("#domains")
        until(lambda: "Not ready" in head.inner_text(), 30, "Settings › Domains › Firewall to say it isn't ready", seen=section.inner_text)
        text = section.inner_text()
        assert "The firewall isn't ready" in text and "Zone › Zone WAF › Edit" in text, text

        gitberth.open(w.page, f"/apps/{w.app.key}/network")
        card = w.page.locator(CARD)
        card.wait_for()
        zones = until(lambda: card.locator("#gb-firewall-zones").inner_text() if card.locator("#gb-firewall-zones").count() else None, 30,
                      "the card's zone line", seen=card.inner_text)
        assert "Can't change" in zones and "Zone › Zone WAF › Edit" in zones, zones

        written = len(cloudflare.rules(w.zone, CUSTOM))
        status, body = api(gitberth, w.api, "set_app_firewall", {"app": w.app.key, "block_countries": ["RU"]})
        assert status == 200, body
        assert any(n["problem"] and "Zone › Zone WAF › Edit" in n["text"] for n in body["at_cloudflare"]), body
        assert len(cloudflare.rules(w.zone, CUSTOM)) == written
    finally:
        cloudflare.change_token(w.token, permissions=list(cloudflare.ALL))
    # Given the permissions back, Save firewall puts it there.
    gitberth.open(w.page, f"/apps/{w.app.key}/network")
    card = w.page.locator(CARD)
    card.wait_for()
    card.get_by_role("button", name="Save firewall").click()
    gitberth.snackbar(w.page, re.escape("Saved: the firewall is at Cloudflare."))
    assert described(cloudflare.rules(w.zone, CUSTOM)) == ["Block bad bots", THEIRS["description"], f"{w.mark}blocked countries and addresses"]
