# Firewall

Block countries and addresses, let your own addresses through, limit how many requests one visitor may send, and turn on Cloudflare's "under attack" check, for one app's domains, the way Vercel's firewall works. The rules run at Cloudflare, before a visitor gets anywhere near your host: Gitberth writes them into your zones there through its Cloudflare token, as its own rules, and leaves the rules you made alone.

An app's firewall covers its domains and the other names of their www redirects. Its LAN address isn't covered (your LAN is yours), and neither are its previews, its environments and its site name.

## Before you start

- [Domains](domains.md) are set up: Gitberth has a Cloudflare token, and the app has a domain.
- Give the token two more permissions (edit the token in Cloudflare's dashboard; it keeps its value):
  - **Zone › Zone WAF › Edit**, for custom rules and rate limiting rules (blocks and the rate limit)
  - **Zone › Config Rules › Edit**, for configuration rules (under attack)

  for the zones of your apps' domains.

**Settings › Domains (Cloudflare) › Firewall** says whether the token can read each zone's rules: **Ready**, or what it lacks for which zone. **Check the firewall** asks again after you change the token. A token that may read the rules but not change them is told when an app's firewall is saved.

## Set up an app's firewall

1. Open the app's **Network** tab. The **Firewall** card is under **Protection**.
2. Fill in what you need (each part below), and click **Save firewall**.

Gitberth puts the rules at Cloudflare at once, and the card lists what it did there ("Added "Gitberth 3fa94c21: blocked countries and addresses" to example.com's custom rules") and what it couldn't. Above the fields, each zone of the app's domains says **In place**, **Not yet** or **Can't change**, read from Cloudflare when the card opens; **Check again** reads it again and keeps what you typed.

To take the firewall off, empty the fields, turn the rate limit and under attack off, and click **Save firewall**: Gitberth removes its rules for the app.

Every change is in the [audit log](audit-log.md): the app's firewall as you saved it (each part, before and after), and each rule Gitberth added, changed or removed at Cloudflare, or couldn't.

### Block countries and addresses

- **Blocked countries**: type a country's name or code and pick it from the list. Visitors whose address Cloudflare places in one of them get Cloudflare's block page. **Tor** (T1) and **Unknown** (XX) are in the list too, as Cloudflare names them.
- **Blocked addresses**: addresses and ranges, one per line: `203.0.113.7`, `198.51.100.0/24`, `2001:db8::/32`. A range is kept from its first address (`198.51.100.7/24` is saved as `198.51.100.0/24`). Up to 200.

### Let addresses through

**Allowed addresses** always get through: the blocks, the rate limit and under attack skip them. Your office, your own connection or a monitoring service, say. Allow one address inside a blocked range to let just that one in. On their own, allowed addresses change nothing.

### Rate limit

Turn **Rate limit** on, and say how many **requests** one visitor may send **per** period (10 seconds to an hour), and how long a visitor over that is **then blocked for** (10 seconds to a day). A visitor is one address, counted at each of Cloudflare's data centers, as Cloudflare counts; the app's domains count together.

Cloudflare's plans set what a rate limit can do (see [Cloudflare's plans](#cloudflares-plans)): the Free plan can't limit one domain's requests, so Gitberth doesn't make a rate limit there and the card says so.

### Under attack

**Under attack** turns on Cloudflare's "I'm Under Attack" check for the app's domains only: each visitor's browser is checked for a few seconds before it reaches the app, which stops most bots. Visitors without JavaScript (scripts, API clients) don't get through, so use it while the app is under attack, then turn it off. The rest of the zone isn't touched.

## What Gitberth makes in Cloudflare

Cloudflare's free plan allows only a few rules in a zone, so Gitberth packs the firewalls of every app with a domain in the same zone into as few rules as it can. You'll see them with the zone's security rules (custom and rate limiting rules) and configuration rules in Cloudflare's dashboard, named with "Gitberth" and this Gitberth's ID (the first eight digits of its install ID, `3fa94c21` below), so two Gitberths with apps in the same zone, a live one and a test copy say, each change only their own:

| Rule | Where | What it does |
| --- | --- | --- |
| Gitberth 3fa94c21: blocked countries and addresses | Custom rules | Blocks each app's countries and addresses on its domains, its allowed addresses left out |
| Gitberth 3fa94c21: allowed addresses skip the rate limit | Custom rules | Lets each app's allowed addresses past the rate limiting rules on its domains (made only when an app has both) |
| Gitberth 3fa94c21: rate limit, 100 requests per 10 seconds, then blocked for 1 minute | Rate limiting rules | One per rate limit: apps with the same numbers share one rule, so a visitor's requests to either count together |
| Gitberth 3fa94c21: under attack | Configuration rules | Sets the security level to "I'm Under Attack" on each app's domains, its allowed addresses left out |

A rule that would be longer than Cloudflare takes (4,096 characters) is split in two, the second one named with "(2)". Gitberth adds its rules after the zone's other rules, and only ever changes or removes rules whose name starts with **Gitberth** and its own ID: change one of those by hand and Gitberth puts it back the next time it puts the firewalls at Cloudflare (below). Rename one and it isn't Gitberth's any more (and Gitberth adds its own again). Rules of yours, and another Gitberth's, are never touched.

Rules named **Gitberth:** alone, without an ID, come from before Gitberth put its ID in them. In a zone where this Gitberth had rules then, it takes them as its own once, and replaces them with its named ones; anywhere else, and after that, a rule named **Gitberth:** is someone else's and stays. A copy of Gitberth made by restoring everything from a backup has the same install ID as the Gitberth it came from, so the two take each other's rules for their own: keep a copy's apps out of the live one's zones.

Gitberth puts the firewalls at Cloudflare again whenever they need it: when an app's firewall is saved, when a domain is added to an app with a firewall or taken off it, when such an app is deleted, after a restore, and once after Gitberth starts. When Cloudflare is busy or out of reach, it tries again every 15 minutes. With domains turned off, or no token, the firewall is saved and goes to Cloudflare once it can.

Every firewall is checked again as it's read back, as **Save firewall** checks what you type: an app's firewall restored from a backup made elsewhere (or edited by hand) never puts anything into Cloudflare's rules but countries Cloudflare knows, addresses and ranges, and a rate limit Cloudflare offers. Anything else is left out, and the card (and the restore's report) says what.

## Cloudflare's plans

What each plan allows in a zone, as Cloudflare's docs say it:

| Plan | Custom rules | Rate limiting rules | Configuration rules | Rate limit period | Blocked for |
| --- | --- | --- | --- | --- | --- |
| Free | 5 | 1, but it can't name a domain: no rate limit through Gitberth | 10 | 10 seconds | 10 seconds |
| Pro | 20 | 2 | 25 | up to 1 minute | up to 1 hour |
| Business | 100 | 5 | 50 | up to 10 minutes | up to 1 day |
| Enterprise | 1,000 | 100 | 300 | up to 1 hour | up to 1 day |

Your own rules count too. When a zone has no room left, or an app's rate limit asks for more than the plan gives, Gitberth makes what fits and the card says plainly what isn't applied and why, for example: "Cloudflare's Free plan allows 5 rules in example.com's custom rules, and 5 are taken by rules Gitberth didn't make, so the blocked countries and addresses of inkwell aren't applied there."

## When it isn't at Cloudflare

| The card says | What to do |
| --- | --- |
| Domains are turned off in Settings… / Gitberth has no Cloudflare token yet… | Turn domains on, or save a token, in **Settings › Domains (Cloudflare)**. The firewall is saved and goes to Cloudflare then. |
| Give the app a domain first | The firewall works on the app's domains: add one on the **Domains** card. |
| Cloudflare didn't let Gitberth's token read example.com's custom rules. The token needs … Zone › Zone WAF › Edit … | Give the token **Zone › Zone WAF › Edit** (and **Zone › Config Rules › Edit**) for that zone, then click **Save firewall**. |
| …'s rate limit isn't applied on example.com: on Cloudflare's Free plan a rate limiting rule can't name a domain… | Cloudflare's Pro plan and up can limit one domain. The rest of the firewall is in place. |
| Cloudflare's Pro plan allows 2 rules in example.com's rate limiting rules… | Give apps the same rate limit (they share a rule), remove a rule of yours there, or move to a bigger plan. |
| …'s firewall doesn't reach www.example.org: Gitberth's token can't see a Cloudflare zone for it | Give the token that zone too, or add the domain to Cloudflare. |
| Not yet: 1 rule to add… | Click **Save firewall**: Gitberth puts it there. |

## For scripts and AI agents

`get_app_firewall` reads an app's firewall (and how it's doing at Cloudflare), and `set_app_firewall` changes it and puts it at Cloudflare at once, with an Admin token: see [AI agents](ai-agents.md) and the [API reference](../reference/api.md).

## Related

- [Domains](domains.md): the Cloudflare token, and how a domain reaches the app.
- [Password protection](protection.md): a password in front of an app, or Cloudflare Access.
- [Networking](networking.md): every way an app is reached.
