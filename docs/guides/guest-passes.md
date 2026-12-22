# Guest passes

A guest pass lets someone use Gitberth from anywhere: you give them an address and a key, and the key signs them in. The
address is a random name of 8 hex digits under the [sites](sites.md)' domain, like `https://3fa94c21.example.net`,
reached through your Cloudflare Tunnel; the key is 256 hex characters. Three wrong keys end the pass, and with it the
address. Gitberth's own address stays on your LAN as it is.

## Before you start

Guest passes need the sites' domain: a pass's address is a name under it, which the domain's catch-all DNS record
already covers. Set one up in **Settings › Sites** first (see [Sites](sites.md#choose-the-sites-domain)).

## Make a guest pass

1. Open **Settings › Guest passes**.
2. Choose what the key does:
   - **One-time**: it signs a guest in once. The address stays open for that guest until the pass ends; the key signs no
     one else in.
   - **Until revoked**: it signs a guest in as often as it's given, while the pass is alive.
3. Choose how long the address is open: **30 minutes**, **1 hour**, **1 day** or **Always** (until you revoke it). When
   the time is up, the pass ends.
4. Click **Create guest pass**.

Gitberth shows the pass's address and its key, each with a copy button. Copy both now: the key isn't shown again.
Gitberth keeps only its SHA-256, so nobody can read it back, you included. Send both to your guest, ideally by two
different routes.

The address goes to Gitberth within a few seconds: the tunnel gets a route for it, ahead of the sites' catch-all.

## What your guest sees

At the address, a page asks for the key, and nothing else: none of Gitberth, and never the admin password.

- **The right key** signs them in to Gitberth as admin, at that address, until the pass ends.
- **A wrong key** is counted, and the page says how many more the pass takes. **The third wrong key ends the pass** and
  its address, at once.
- **A one-time key given again** gets "This key was used already", and doesn't count as wrong.
- **A pass that ended** gets "This guest pass doesn't work".

A guest can do everything an Admin can, but five things, which would let them keep coming back after the pass ends:
manage people, change a password, make API tokens, make or revoke guest passes, and give an app access to the host (or
reach into one that has it: its terminal, its files, what runs in it; see [Access to the host](users.md#access-to-the-host)).
Restoring picked apps from a backup is refused to a guest too, and restoring a whole backup is an Owner's alone. Those are for Gitberth's own address. The
API, the MCP server and the hooks aren't at a pass's address either.

## Revoke a pass, and when passes end

**Revoke**, on a pass's row in **Settings › Guest passes**, ends it at once. A pass also ends at the end of the time its
address was open for, and at its third wrong key. When it ends:

- its key signs no one in, and its address answers "This guest pass doesn't work" until its route is gone, a few
  seconds later;
- a guest signed in with it is signed out: their open page goes back to the address, which no longer lets them in.

The list shows each pass alive, and the ones that ended in the last 30 days, with:

| Column | What it says |
|---|---|
| **Address** | The pass's address; open it to see what your guest sees. |
| **Key** | The key's last 4 characters, and **one-time** or **until it ends**. |
| **Open until** | When the address closes, or **Until revoked**. |
| **Now** | **Waiting** (nobody signed in yet), **Signed in 2×**, **Used** (a one-time key that signed someone in), with the tries left after a wrong key; or why it ended: **revoked**, **three wrong keys** or **its time was up**. |

Changing the first Owner's password signs guests out too, as it does every other browser of theirs.

## What the audit log records

Every pass made, revoked or ended, every sign-in with one and every wrong key, with the address it came from (see the
[audit log](audit-log.md)). Things a guest changes are recorded under **guest 3fa94c21**, the pass's name.

## How it works

```mermaid
flowchart TB
    guest["A guest opens<br/>https://3fa94c21.example.net"] --> cf["Cloudflare: the sites' catch-all<br/>DNS record, *.example.net"]
    cf --> tunnel["The tunnel's route for<br/>3fa94c21.example.net"]
    tunnel --> gate["Gitberth, as the pass's marker host:<br/>the key prompt, or Gitberth for a guest signed in with it"]
```

The tunnel's route for a pass sends its address to Gitberth with a Host of its own,
`g-3fa94c21.guest.gitberth.invalid`, which only the tunnel sets: Gitberth knows from it which pass the request came
through, and answers only as that pass allows. The route goes when the pass ends. A random name nobody has a pass for
goes to the sites' catch-all instead, which answers **Nothing here**.

## Related

- [Sites](sites.md): the domain the passes' addresses are under.
- [Gitberth's settings](../reference/gitberth-settings.md#guest-passes).
- [Domains](domains.md): Gitberth's Cloudflare token and tunnel.
